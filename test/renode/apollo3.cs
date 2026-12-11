// SPDX-License-Identifier: LGPL-2.1-or-later
// Apollo3 peripherals for Renode, written from the datasheet and the register descriptions.
using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using Antmicro.Renode.Core;
using Antmicro.Renode.Core.Structure;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals;
using Antmicro.Renode.Peripherals.Bus;
using Antmicro.Renode.Peripherals.CPU;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Peripherals.Miscellaneous;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Peripherals.UART;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Timers
{
    // System timer, part of the CTIMER block. Outputs 0 to 7 are compare A to H, 8 is the overflow.
    // Runs in steps of 1/256 count, so that a compare fires right when the counter changes and not up to a count later.
    public class Apollo3_STimer : IDoubleWordPeripheral, INumberedGPIOOutput, IKnownSize
    {
        public Apollo3_STimer(IMachine machine)
        {
            this.machine = machine;
            counter = new LimitTimer(machine.ClockSource, 32768, this, "STTMR", limit: Modulus * Steps,
                direction: Direction.Ascending, eventEnabled: true);
            counter.LimitReached += () => Raise(0x100);
            for(var i = 0; i < 8; i++)
            {
                var index = i;
                compare[i] = new LimitTimer(machine.ClockSource, 32768, this, "SCMPR" + i, limit: Modulus * Steps,
                    direction: Direction.Ascending, workMode: WorkMode.OneShot, eventEnabled: true);
                compare[i].LimitReached += () => Match(index);
            }
            Connections = Enumerable.Range(0, 9).ToDictionary(i => i, i => (IGPIO)new GPIO());
            Reset();
        }

        public void Reset()
        {
            config = Freeze;
            enable = status = postedClear = 0;
            counter.Reset();
            counter.Value = StartCount * Steps;
            for(var i = 0; i < 8; i++)
            {
                compare[i].Reset();
                compareValue[i] = 0;
            }
            Update();
        }

        public uint ReadDoubleWord(long offset)
        {
            Sync();
            LandClear();
            if(offset >= 0x150 && offset < 0x170)
            {
                return compareValue[(offset - 0x150) / 4];
            }
            switch(offset)
            {
            case 0x140: return config;
            case 0x144: return Count;
            case 0x300: return enable;
            case 0x304: return status;
            default: this.Log(LogLevel.Error, "Read of unknown register 0x{0:X}", offset); return 0;
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            Sync();
            LandClear();
            if(offset >= 0x150 && offset < 0x170)
            {
                var i = (int)(offset - 0x150) / 4;
                if(value < 2)
                {
                    this.Log(LogLevel.Error, "Delta {0} on compare {1}, the hardware may miss it", value, i);
                }
                compareValue[i] = Count + value; // the register takes a distance
                Arm(i);
                return;
            }
            switch(offset)
            {
            case 0x140: WriteConfig(value); break;
            case 0x300: enable = value; Update(); break;
            case 0x308:
                if(PostedClear)
                {
                    postedClear |= value;
                }
                else
                {
                    status &= ~value;
                    Update();
                }
                break;
            case 0x30C: status |= value; Update(); break;
            default: this.Log(LogLevel.Error, "Write to unknown register 0x{0:X}", offset); break;
            }
        }

        public long Size => 0x400;
        public IReadOnlyDictionary<int, IGPIO> Connections { get; }

        // Counter value after Reset(). Close to 0xFFFFFFFF it tests the wrap that takes 36 hours.
        public uint StartCount { get; set; }
        // Erratum ERR026: every n-th time the counter steps over compare A. 0 turns it off.
        public uint SkipEvery { get; set; }
        public uint Skipped { get; private set; }
        // A write to STMINTCLR lands only at the next access to the timer, as a write that still waits in the bus. Until
        // then the interrupt lines stay up.
        public bool PostedClear { get; set; }

        private void LandClear()
        {
            if(postedClear != 0)
            {
                status &= ~postedClear;
                postedClear = 0;
                Update();
            }
        }

        private void Match(int i)
        {
            if(i == 0)
            {
                matches++;
                if(SkipEvery != 0 && matches % SkipEvery == 0)
                {
                    Skipped++;
                    counter.Value = (counter.Value + Steps) % (Modulus * Steps);
                    if(compareValue[1] == Count)
                    {
                        compare[1].Enabled = false;
                        Match(1);
                    }
                    else
                    {
                        Arm(1);
                    }
                    return;
                }
            }
            Raise(1u << i);
        }

        private void WriteConfig(uint value)
        {
            var changed = config ^ value;
            config = value;
            if((changed & (Freeze | Clear | 0xF)) != 0)
            {
                counter.Enabled = false;
                if(Frequency != 0)
                {
                    counter.Frequency = Frequency * Steps;
                }
                if((value & Clear) != 0)
                {
                    counter.Value = 0;
                }
                counter.Enabled = Running;
                changed |= 0xFF00;
            }
            for(var i = 0; i < 8; i++)
            {
                if((changed & (0x100u << i)) != 0)
                {
                    Arm(i);
                }
            }
        }

        // Fires when the counter is equal to the compare value, never later
        private void Arm(int i)
        {
            compare[i].Reset();
            if(!Running || (config & (0x100u << i)) == 0)
            {
                return;
            }
            var distance = (compareValue[i] * Steps + Modulus * Steps - counter.Value) % (Modulus * Steps);
            compare[i].Frequency = Frequency * Steps;
            compare[i].Limit = distance == 0 ? Modulus * Steps : distance;
            compare[i].Enabled = true;
        }

        private void Raise(uint bits)
        {
            status |= bits;
            Update();
        }

        private void Update()
        {
            var active = status & enable;
            for(var i = 0; i < 8; i++)
            {
                Connections[i].Set((active & (1u << i)) != 0);
            }
            Connections[8].Set((active & 0x1F00) != 0);
        }

        private void Sync()
        {
            if(machine.SystemBus.TryGetCurrentCPU(out var cpu))
            {
                cpu.SyncTime();
            }
        }

        private uint Count => (uint)(counter.Value / Steps);
        private ulong Frequency => (config & 0xF) < 7 ? Frequencies[config & 0xF] : 0;
        private bool Running => (config & (Freeze | Clear)) == 0 && Frequency != 0;

        private uint config, enable, status, matches, postedClear;
        private readonly uint[] compareValue = new uint[8];
        private readonly LimitTimer[] compare = new LimitTimer[8];
        private readonly LimitTimer counter;
        private readonly IMachine machine;

        private static readonly ulong[] Frequencies = { 0, 3000000, 187500, 32768, 16384, 1024, 1024 };
        private const ulong Modulus = 1UL << 32, Steps = 256;
        private const uint Freeze = 0x80000000, Clear = 0x40000000;
    }

    // Virtual time in cycles of 48 MHz. Near the end of a time quantum SyncTime() of the CPU has no effect, and the
    // time of Renode stays behind by some microseconds. The number of executed instructions fills the gap.
    public class Apollo3_Clock
    {
        public Apollo3_Clock(IMachine machine, IPeripheral owner)
        {
            this.machine = machine;
            time = new LimitTimer(machine.ClockSource, TicksPerSecond, owner, "time", limit: 1UL << 60,
                direction: Direction.Ascending, enabled: true);
        }

        // To be called at each register access
        public void Sync()
        {
            cpuTime = 0;
            if(machine.SystemBus.TryGetCurrentCPU(out var cpu))
            {
                cpu.SyncTime();
                if(cpu is BaseCPU core)
                {
                    var executed = (long)(core.ExecutedInstructions * TicksPerMicro / core.PerformanceInMips);
                    asleep = Math.Max(asleep, (long)time.Value - executed);
                    cpuTime = (ulong)(executed + asleep);
                }
            }
        }

        public LimitTimer CreateTimer(IPeripheral owner, string name, Action action)
        {
            var timer = new LimitTimer(machine.ClockSource, TicksPerSecond, owner, name,
                direction: Direction.Ascending, eventEnabled: true);
            timer.LimitReached += () =>
            {
                timer.Enabled = false;
                if(OnOtherMachine)
                {
                    // Our CPU may run right now, so the action waits for the next sync point, where all CPUs stop.
                    // ponytail: up to one quantum late, and the plain LimitTimers of this file are not covered
                    machine.HandleTimeDomainEvent<Action>(Expire, action, true);
                    return;
                }
                Expire(action);
            };
            return timer;
        }

        // Machines share one time source, and the CPU thread of each machine advances the clocks of all
        private bool OnOtherMachine => !machine.SystemBus.TryGetCurrentCPU(out _)
            && EmulationManager.Instance.CurrentEmulation.Machines.Any(
                x => x != machine && x.SystemBus.TryGetCurrentCPU(out _));

        private void Expire(Action action)
        {
            cpuTime = 0; // the time of the event counts
            action();
        }

        public void Start(LimitTimer timer, ulong ticks)
        {
            var now = time.Value; // read once, another CPU thread may advance it
            timer.Reset();
            timer.Limit = Math.Max(ticks + Math.Max(now, cpuTime) - now, 1);
            timer.Enabled = true;
        }

        public ulong Now => Math.Max(time.Value, cpuTime);

        public const ulong TicksPerMicro = 48, TicksPerSecond = TicksPerMicro * 1000000;

        private ulong cpuTime;
        private long asleep;
        private readonly LimitTimer time;
        private readonly IMachine machine;
    }
}

namespace Antmicro.Renode.Peripherals.UART
{
    // Unlike the PL011 model of Renode this one takes time to send, has FIFOs of 32 bytes that can be full, and raises
    // its interrupts only when a FIFO passes the trigger level.
    public class Apollo3_UART : IDoubleWordPeripheral, IUART, IKnownSize
    {
        public Apollo3_UART(IMachine machine, int powerBit)
        {
            this.machine = machine;
            this.powerBit = powerBit;
            IRQ = new GPIO();
            transmitter = new LimitTimer(machine.ClockSource, 115200, this, "tx", limit: 10, eventEnabled: true);
            transmitter.LimitReached += CharacterSent;
            receiver = new LimitTimer(machine.ClockSource, 115200, this, "rx", limit: 10, eventEnabled: true);
            receiver.LimitReached += CharacterArrived;
            timeout = new LimitTimer(machine.ClockSource, 115200, this, "timeout", limit: 32,
                workMode: WorkMode.OneShot, eventEnabled: true);
            timeout.LimitReached += () => Raise(RT);
            Reset();
        }

        public void Reset()
        {
            transmitter.Enabled = receiver.Enabled = timeout.Enabled = false;
            tx.Clear();
            rx.Clear();
            line.Clear();
            ibrd = fbrd = lcrh = ier = ies = 0;
            cr = 0x300;
            ifls = 0x12;
            overrun = false;
            Update();
        }

        public uint ReadDoubleWord(long offset)
        {
            Check(offset);
            switch(offset)
            {
            case 0x00:
                if(rx.Count == 0)
                {
                    this.Log(LogLevel.Error, "Read from the empty receive FIFO");
                    return 0;
                }
                var value = rx.Dequeue();
                if(rx.Count == 0)
                {
                    timeout.Enabled = false;
                    ies &= ~RT;
                }
                if(rx.Count < Levels[(ifls >> 3) & 7])
                {
                    ies &= ~RX;
                }
                Update();
                return value;
            case 0x18:
                return (transmitter.Enabled ? 0x8u : 0) | (rx.Count == 0 ? 0x10u : 0) | (tx.Count >= Depth ? 0x20u : 0)
                    | (rx.Count >= Depth ? 0x40u : 0) | (tx.Count == 0 ? 0x80u : 0);
            case 0x24: return ibrd;
            case 0x28: return fbrd;
            case 0x2C: return lcrh;
            case 0x30: return cr;
            case 0x34: return ifls;
            case 0x38: return ier;
            case 0x3C: return ies;
            case 0x40: return ies & ier;
            default: this.Log(LogLevel.Error, "Read of unknown register 0x{0:X}", offset); return 0;
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            Check(offset);
            switch(offset)
            {
            case 0x00:
                if((cr & 0x109) != 0x109 || ClockHz == 0 || ibrd == 0)
                {
                    this.Log(LogLevel.Error, "Data written while the transmitter is off");
                    return;
                }
                if(tx.Count >= Depth)
                {
                    this.Log(LogLevel.Error, "Data written to the full transmit FIFO");
                    return;
                }
                tx.Enqueue((byte)value);
                if(!transmitter.Enabled)
                {
                    StartCharacter();
                }
                return;
            case 0x20: return;
            case 0x24: ibrd = value; return;
            case 0x28: fbrd = value; return;
            case 0x2C:
                lcrh = value;
                activeDivisor = ibrd * 64 + fbrd; // the divisor takes effect here
                return;
            case 0x30:
                cr = value;
                if(transmitter.Enabled && ((cr & 0x109) != 0x109 || ClockHz == 0))
                {
                    this.Log(LogLevel.Error, "Transmitter turned off while it sends");
                    transmitter.Enabled = false;
                    tx.Clear();
                }
                return;
            case 0x34: ifls = value; return;
            case 0x38: ier = value; Update(); return;
            case 0x44: ies &= ~value; Update(); return;
            default: this.Log(LogLevel.Error, "Write to unknown register 0x{0:X}", offset); return;
            }
        }

        // From the host
        public void WriteChar(byte value)
        {
            line.Enqueue(value);
            if(!receiver.Enabled)
            {
                receiver.Frequency = BaudRate == 0 ? 115200 : BaudRate;
                receiver.Value = receiver.Limit;
                receiver.Enabled = true;
            }
        }

        public event Action<byte> CharReceived;

        public long Size => 0x1000;
        public GPIO IRQ { get; }
        public uint BaudRate => activeDivisor == 0 ? 0 : (uint)(ClockHz * 4 / activeDivisor);
        public Bits StopBits => (lcrh & 8) != 0 ? Bits.Two : Bits.One;
        public Parity ParityBit => (lcrh & 2) == 0 ? Parity.None : (lcrh & 4) != 0 ? Parity.Even : Parity.Odd;
        public uint Overruns { get; private set; }
        // Everything sent so far, in base64
        public string Output => Convert.ToBase64String(sent.ToArray());
        public uint MaxTransmitFill { get; private set; }

        private void StartCharacter()
        {
            MaxTransmitFill = Math.Max(MaxTransmitFill, (uint)tx.Count);
            var before = tx.Count;
            shift = tx.Dequeue();
            if(before > Levels[ifls & 7] && tx.Count <= Levels[ifls & 7])
            {
                Raise(TX);
            }
            transmitter.Frequency = BaudRate;
            transmitter.Value = transmitter.Limit;
            transmitter.Enabled = true;
        }

        private void CharacterSent()
        {
            transmitter.Enabled = false;
            sent.Add(shift);
            CharReceived?.Invoke(shift);
            if(tx.Count > 0)
            {
                StartCharacter();
            }
        }

        private void CharacterArrived()
        {
            var value = line.Dequeue();
            receiver.Enabled = line.Count > 0;
            if((cr & 0x209) != 0x209 || !Powered)
            {
                this.Log(LogLevel.Warning, "Character arrived while the receiver is off");
                return;
            }
            if(rx.Count >= Depth)
            {
                Overruns++;
                overrun = true;
                return;
            }
            rx.Enqueue(value | (overrun ? 0x800u : 0));
            overrun = false;
            if(rx.Count == Levels[(ifls >> 3) & 7])
            {
                Raise(RX);
            }
            timeout.Frequency = BaudRate;
            timeout.Value = timeout.Limit;
            timeout.Enabled = true;
        }

        private void Raise(uint bits)
        {
            ies |= bits;
            Update();
        }

        private void Update()
        {
            IRQ.Set((ies & ier) != 0);
        }

        private void Check(long offset)
        {
            if(!Powered)
            {
                this.Log(LogLevel.Error, "Access to register 0x{0:X} without power", offset);
            }
            if(machine.SystemBus.TryGetCurrentCPU(out var cpu))
            {
                cpu.SyncTime();
            }
        }

        // Enabled, and the domain of both UARTs is up
        private bool Powered => (machine.SystemBus.ReadDoubleWord(0x40021008) >> powerBit & 1) != 0
            && (machine.SystemBus.ReadDoubleWord(0x40021018) & 4) != 0;
        private ulong ClockHz => (cr & 8) == 0 ? 0 : Clocks[(cr >> 4) & 7];

        private byte shift;
        private bool overrun;
        private uint ibrd, fbrd, lcrh, cr, ifls, ier, ies, activeDivisor;
        private readonly List<byte> sent = new List<byte>();
        private readonly Queue<byte> tx = new Queue<byte>();
        private readonly Queue<uint> rx = new Queue<uint>();
        private readonly Queue<byte> line = new Queue<byte>();
        private readonly LimitTimer transmitter, receiver, timeout;
        private readonly IMachine machine;
        private readonly int powerBit;

        private const int Depth = 32;
        private const uint RX = 0x10, TX = 0x20, RT = 0x40;
        private static readonly int[] Levels = { 4, 8, 16, 24, 28, 28, 28, 28 };
        private static readonly ulong[] Clocks = { 0, 24000000, 12000000, 6000000, 3000000, 0, 0, 0 };
    }
}

namespace Antmicro.Renode.Peripherals.GPIOPort
{
    // State of a line. Unknown: something drives it, but the datasheet does not tell the level.
    public enum Line
    {
        None,
        Low,
        High,
        Unknown
    }

    // Pads as in figure 60 of the datasheet. The level is resolved from all drivers and pull-ups after every register
    // write. A line without driver and pull-up reads 0.
    public class Apollo3_GPIO : BaseGPIOPort, IDoubleWordPeripheral, IKnownSize
    {
        public Apollo3_GPIO(IMachine machine) : base(machine, Pads)
        {
            IRQ = new GPIO();
            Clock = new Apollo3_Clock(machine, this);
            for(var i = 0; i < Pads; i++)
            {
                net[i] = i;
            }
            Reset();
        }

        // Levels from outside and wires stay
        public override void Reset()
        {
            Array.Clear(regs, 0, regs.Length);
            for(var i = 0; i < 13; i++)
            {
                regs[i] = 0x18181818;
            }
            regs[5] = 0x18180202; // SWD
            latch = outputEnable = enable = status = 0;
            unlocked = false;
            InReset = true;
            Evaluate();
            InReset = false;
            status = 0;
            IRQ.Unset();
        }

        // Drives a pad from outside, until Release()
        public override void OnGPIO(int number, bool value)
        {
            if(CheckPinNumber(number))
            {
                DriveOutside(number, value ? Line.High : Line.Low);
            }
        }

        public void Release(int pad)
        {
            DriveOutside(pad, Line.None);
        }

        // A wire between two pads
        public void Connect(int pad, int other)
        {
            var old = net[other];
            for(var i = 0; i < Pads; i++)
            {
                net[i] = net[i] == old ? net[pad] : net[i];
            }
            Evaluate();
        }

        public void Disconnect(int pad)
        {
            if(net.Count(x => x == net[pad]) > 1)
            {
                net[pad] = Enumerable.Range(0, Pads).First(x => !net.Contains(x));
                Evaluate();
            }
        }

        public bool IsConnected(int pad, int other) => net[pad] == net[other];

        // Typical value of the selected pull-up, 0 without. Negative: pull-down, pad 20 only.
        public int PullUpOhms(int pad)
        {
            if((Pad(pad) & 1) == 0)
            {
                return 0;
            }
            return pad == 20 ? -33000 : PadsWithI2C.Contains(pad) ? I2CPullUps[Pad(pad) >> 6] : 20000;
        }

        public uint ReadDoubleWord(long offset)
        {
            Clock.Sync();
            switch(offset)
            {
            case 0x60: return unlocked ? 1u : 0u;
            case 0x80: return (uint)ReadPins();
            case 0x84: return (uint)(ReadPins() >> 32);
            case 0x88: return (uint)latch;
            case 0x8C: return (uint)(latch >> 32);
            case 0xA0: return (uint)outputEnable;
            case 0xA4: return (uint)(outputEnable >> 32);
            case 0x200: return (uint)enable;
            case 0x204: return (uint)ReadStatus(0);
            case 0x210: return (uint)(enable >> 32);
            case 0x214: return (uint)(ReadStatus(32) >> 32);
            default: return regs[offset / 4];
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            Clock.Sync();
            ulong low = value, high = ((ulong)value << 32) & PadMask;
            switch(offset)
            {
            case 0x60: unlocked = value == 0x73; return;
            case 0x88: latch = (latch & ~LowMask) | low; break;
            case 0x8C: latch = (latch & LowMask) | high; break;
            case 0x90: latch |= low; break;
            case 0x94: latch |= high; break;
            case 0x98: latch &= ~low; break;
            case 0x9C: latch &= ~high; break;
            case 0xA0: outputEnable = (outputEnable & ~LowMask) | low; break;
            case 0xA4: outputEnable = (outputEnable & LowMask) | high; break;
            case 0xA8: outputEnable |= low; break;
            case 0xAC: outputEnable |= high; break;
            case 0xB4: outputEnable &= ~low; break;
            case 0xB8: outputEnable &= ~high; break;
            case 0x200: enable = (enable & ~LowMask) | low; break;
            case 0x208: status &= ~low; break;
            case 0x20C: status |= low; break;
            case 0x210: enable = (enable & LowMask) | high; break;
            case 0x218: status &= ~high; break;
            case 0x21C: status |= high; break;
            case 0x80:
            case 0x84:
            case 0x204:
            case 0x214:
                this.Log(LogLevel.Error, "Write to read-only register 0x{0:X}", offset);
                return;
            default:
                if((offset < 0x60 || (offset >= 0xE0 && offset < 0x114)) && !unlocked)
                {
                    this.Log(LogLevel.Error, "Pad register 0x{0:X} written while locked", offset);
                    return;
                }
                for(var i = 0; i < 4; i++)
                {
                    if(offset < 0x34 && ((regs[offset / 4] ^ value) >> (i * 8) & 0x38) != 0)
                    {
                        SwitchedPads |= 1UL << (int)(offset + i);
                    }
                    if(offset >= 0xE0 && offset < 0x114 && (value >> (i * 8) & 1) != 0)
                    {
                        this.Log(LogLevel.Error, "Drive strength above 4 mA on pad {0} (ERR021)", offset - 0xE0 + i);
                    }
                }
                regs[offset / 4] = value;
                break;
            }
            for(var i = 0; i < Pads && (offset < 0x60 || (offset >= 0xA0 && offset < 0xBC)); i++)
            {
                if(Function(i) == 3 && (Cfg(i) & 6) == 2 && Bit(outputEnable, i))
                {
                    this.Log(LogLevel.Error, "Push-pull pad {0} has its bit in EN set, which selects fast GPIO", i);
                }
            }
            Evaluate();
        }

        // For the models of other blocks

        // The output of a block that reaches the pad with this function
        public void Attach(int pad, int function, Func<Line> output)
        {
            outputs[pad, function] = output;
        }

        // Called after every change, with the levels already resolved
        public event Action Changed;

        // To be called when an output of Attach() changes
        public void Evaluate()
        {
            if(evaluating)
            {
                again = true;
                return;
            }
            evaluating = true;
            do
            {
                again = false;
                Resolve();
                Changed?.Invoke();
                SwitchedPads = 0;
            }
            while(again);
            evaluating = false;
            IRQ.Set((status & enable) != 0);
        }

        public void DriveOutside(int pad, Line value)
        {
            outside[pad] = value;
            Evaluate();
        }

        public void PullUpOutside(int pad, bool value)
        {
            pullUpOutside[pad] = value;
            Evaluate();
        }

        // What drives the line. None if only a pull-up is there.
        public Line Driver(int pad) => driver[net[pad]];
        public bool Level(int pad) => State[pad];
        // What the blocks get from the pad
        public bool Input(int pad) => Bit(input, pad);
        public bool InputOpen(int pad) => (Pad(pad) & 2) != 0 && !IsAnalog(pad) && (Cfg(pad) & 9) != 1;
        public int Function(int pad) => (int)(Pad(pad) >> 3 & 7);
        // Pads that got another function in the register write that is being evaluated
        public ulong SwitchedPads { get; private set; }
        public bool InReset { get; private set; }

        public Apollo3_Clock Clock { get; }

        public long Size => 0x400;
        public GPIO IRQ { get; }

        // The text of section 11.4.3 against table 650: a GPIO that interrupts on both edges reads 0
        public bool BothReadsZero { get; set; }
        // A pulse on this pad right after its flag was read as 0 while another pad has an interrupt. -1: off
        public int EdgeAfterStatusRead { get; set; } = -1;
        public uint EdgesInjected { get; private set; }

        private ulong ReadStatus(int firstPad)
        {
            var result = status;
            var pad = EdgeAfterStatusRead;
            if(pad >= firstPad && pad < firstPad + 32 && !Bit(status, pad) && (status & enable) != 0)
            {
                EdgesInjected++;
                var before = outside[pad];
                DriveOutside(pad, State[pad] ? Line.Low : Line.High);
                DriveOutside(pad, before);
            }
            return result;
        }

        private ulong ReadPins()
        {
            var result = input;
            for(var i = 0; BothReadsZero && i < Pads; i++)
            {
                if(Function(i) == 3 && (Cfg(i) & 1) != 0)
                {
                    result &= ~(1UL << i);
                }
            }
            return result;
        }

        private void Resolve()
        {
            Array.Clear(found, 0, Pads);
            for(var i = 0; i < Pads; i++)
            {
                found[net[i]] |= 1u << (int)Output(i) | 1u << (int)outside[i];
                var pull = PullUpOhms(i);
                found[net[i]] |= pull > 0 || pullUpOutside[i] ? PulledUp : pull < 0 ? PulledDown : 0;
            }
            for(var i = 0; i < Pads; i++)
            {
                bool isLow = (found[i] & 1 << (int)Line.Low) != 0, isHigh = (found[i] & 1 << (int)Line.High) != 0;
                if(isLow && isHigh && !conflict[i])
                {
                    this.Log(LogLevel.Error, "Two outputs against each other on pad {0}",
                        string.Join(", ", Enumerable.Range(0, Pads).Where(x => net[x] == i)));
                }
                conflict[i] = isLow && isHigh;
                driver[i] = isLow ? Line.Low : isHigh ? Line.High
                    : (found[i] & 1 << (int)Line.Unknown) != 0 ? Line.Unknown : Line.None;
            }
            for(var i = 0; i < Pads; i++)
            {
                var line = driver[net[i]];
                State[i] = line == Line.High
                    || (line == Line.None && (found[net[i]] & (PulledUp | PulledDown)) == PulledUp);
                Connections[i].Set(State[i]);

                // The flag is a flip-flop, its clock is the gated level XOR INTD. With both edges the figure is not
                // complete, any change of the gated level sets it as well.
                var direction = (Cfg(i) & 8) != 0;
                var both = (Cfg(i) & 9) == 9;
                var gated = State[i] && InputOpen(i);
                var clock = gated ^ direction;
                if((clock && !Bit(flagClock, i) && (Cfg(i) & 9) != 1) || (both && gated != Bit(input, i)))
                {
                    status |= 1UL << i;
                }
                SetBit(ref flagClock, i, clock);
                SetBit(ref input, i, gated);
            }
        }

        private Line Output(int pad)
        {
            if(Function(pad) != 3)
            {
                return outputs[pad, Function(pad)]?.Invoke() ?? Line.None;
            }
            var value = Bit(latch, pad) ? Line.High : Line.Low;
            switch(Cfg(pad) >> 1 & 3)
            {
            case 1: return value;
            case 2: return value == Line.Low ? Line.Low : Line.None;
            case 3: return Bit(outputEnable, pad) ? value : Line.None;
            default: return Line.None;
            }
        }

        private bool IsAnalog(int pad)
        {
            switch(Function(pad))
            {
            case 0: return (pad >= 11 && pad <= 19) || pad == 29 || (pad >= 31 && pad <= 35);
            case 4: return pad == 34;
            case 5: return pad == 16;
            default: return false;
            }
        }

        private uint Pad(int pad) => regs[pad / 4] >> (pad % 4 * 8) & 0xFF;
        // INTD, OUTCFG, INCFG
        private uint Cfg(int pad) => regs[0x10 + pad / 8] >> (pad % 8 * 4) & 0xF;

        private static bool Bit(ulong value, int bit) => (value >> bit & 1) != 0;

        private static void SetBit(ref ulong value, int bit, bool on)
        {
            value = (value & ~(1UL << bit)) | (on ? 1UL << bit : 0);
        }

        private ulong latch, outputEnable, enable, status, input, flagClock;
        private bool unlocked, evaluating, again;
        private readonly uint[] regs = new uint[0x100];
        private readonly Func<Line>[,] outputs = new Func<Line>[Pads, 8];
        private readonly Line[] outside = new Line[Pads];
        private readonly bool[] pullUpOutside = new bool[Pads];
        private readonly int[] net = new int[Pads];
        // By net
        private readonly uint[] found = new uint[Pads];
        private readonly Line[] driver = new Line[Pads];
        private readonly bool[] conflict = new bool[Pads];

        private const int Pads = 50;
        private const ulong LowMask = 0xFFFFFFFF, PadMask = (1UL << Pads) - 1;
        private const uint PulledUp = 0x10, PulledDown = 0x20;
        private static readonly int[] PadsWithI2C = { 0, 1, 5, 6, 8, 9, 25, 27, 39, 40, 42, 43, 48, 49 };
        private static readonly int[] I2CPullUps = { 1500, 6000, 12000, 24000 };
    }
}

namespace Antmicro.Renode.Peripherals.SPI
{
    // IO master for SPI and I2C, without DMA, command queue, flow control and hardware chip select. SPI works on bytes,
    // I2C on the levels of the pads. Transfers take their time.
    public class Apollo3_IOM : IDoubleWordPeripheral, IKnownSize
    {
        public Apollo3_IOM(Apollo3_GPIO gpio, Apollo3_Power power, int index)
        {
            this.gpio = gpio;
            this.power = power;
            powerBit = 1 + index;
            clockPad = PadTable[index, 0];
            dataPad = PadTable[index, 1];
            outPad = PadTable[index, 2];
            i2cFunction = index < 2 ? 0 : 4;
            spiFunction = i2cFunction + 1;
            random = new Random(index);
            IRQ = new GPIO();
            clock = gpio.Clock;
            engine = clock.CreateTimer(this, "engine", Step);
            gpio.Attach(clockPad, spiFunction,
                () => !SpiOn ? Line.Unknown : (regs[MSPICFG] & 1) != 0 ? Line.High : Line.Low);
            gpio.Attach(outPad, spiFunction, () => Line.Unknown);
            // Open drain. Without power the outputs of the block are taken as 0, which pulls the bus low.
            gpio.Attach(clockPad, i2cFunction, () => !power.IsEnabled(powerBit) || pullClock ? Line.Low : Line.None);
            gpio.Attach(dataPad, i2cFunction, () => !power.IsEnabled(powerBit) || pullData ? Line.Low : Line.None);
            gpio.Changed += PadsChanged;
            power.DevicesChanged += PowerChanged;
            Reset();
        }

        // The pads and the power control are reset as well
        public void Reset()
        {
            alive = wasOn = lastWasSpi = pullClock = pullData = false;
            Stop();
            Clear();
        }

        public uint ReadDoubleWord(long offset)
        {
            if(!Check(offset))
            {
                return 0;
            }
            switch(offset / 4)
            {
            case FIFOPTR:
                return (uint)(output.Count | (Depth - output.Count) << 8
                    | received.Count << 16 | (Depth - received.Count) << 24);
            case FIFOPOP: return Pop((regs[FIFOCTRL] & 1) == 0);
            case INTSTAT: return status;
            case CMDSTAT: return !active ? 4u << 5 : left << 8 | (waitForFifo ? 6u : 2u) << 5 | (regs[CMD] & 0x1F);
            case STATUS: return (IsIdle ? 4u : 0) | (active && Visible ? 2u : 0);
            case FIFOPUSH:
            case INTCLR:
            case INTSET: return 0;
            default:
                if(!Stored.Contains(offset / 4))
                {
                    this.Log(LogLevel.Error, "Read of unknown register 0x{0:X}", offset);
                }
                return regs[offset / 4];
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            if(!Check(offset))
            {
                return;
            }
            var register = offset / 4;
            var changed = regs[register] ^ value;
            if(active && changed != 0 && KeepDuringCommand.Contains(register))
            {
                this.Log(LogLevel.Error, "Register 0x{0:X} changed during a command", offset);
            }
            switch(register)
            {
            case FIFOPUSH: Push(value); return;
            case FIFOPOP:
                if((regs[FIFOCTRL] & 1) != 0)
                {
                    Pop(true);
                }
                return;
            case INTEN: regs[INTEN] = value; Update(); return;
            case INTCLR: status &= ~value; Update(); return;
            case INTSET: Raise(value); return;
            case CMD: Command(value); return;
            case SUBMODCTRL: WriteSubmodules(value); return;
            case CLKCFG:
                WriteResetRelated(register, value);
                if(changed != 0)
                {
                    idleAt = clock.Now + Lag(StartLag);
                }
                return;
            case IOMDBG:
            case FIFOCTRL: WriteResetRelated(register, value); return;
            case MSPICFG:
                if((changed & 3) == 3)
                {
                    this.Log(LogLevel.Error, "SPOL and SPHA changed in one write");
                }
                if((changed & 3) != 0 && (regs[SUBMODCTRL] & 0x11) != 0)
                {
                    this.Log(LogLevel.Error, "SPOL or SPHA changed while a submodule is on");
                }
                regs[MSPICFG] = value;
                gpio.Evaluate();
                return;
            case DCX:
            case CQCFG:
                if(value != 0)
                {
                    this.Log(LogLevel.Error, "Register 0x{0:X} set to 0x{1:X}, not supported", offset, value);
                }
                break;
            default:
                if(!Stored.Contains(register))
                {
                    this.Log(LogLevel.Error, "Write to unknown register 0x{0:X}", offset);
                    return;
                }
                break;
            }
            regs[register] = value;
        }

        public long Size => 0x1000;
        public GPIO IRQ { get; }
        public List<Apollo3_SPIDevice> Devices { get; } = new List<Apollo3_SPIDevice>();
        public bool OnTheWire => active && !ending;
        public int ClockPad => clockPad;
        public int OutPad => outPad;

        public uint Commands { get; private set; }
        // How often the clock had to wait for the FIFO
        public uint Pauses { get; private set; }

        // In IO clocks, added to half a microsecond. STATUS still looks idle for this time after CMD, and not yet idle
        // after the submodule was turned on.
        public uint StartLag { get; set; } = 4;
        // For this time after CMDCMP CMDACT stays set
        public uint EndLag { get; set; } = 4;
        // The last received word is not in the FIFO before CMDACT is cleared. The datasheet allows it, but the blocking
        // read of the HAL fails then.
        public bool LateFifo { get; set; } = true;
        // It comes this long after CMDACT is cleared. Not known from the chip, only to test that a driver checks the FIFO.
        public uint FifoLagMicros { get; set; }
        // Turns off the random register contents after power-up
        public bool CleanPowerUp { get; set; }
        // ERR009: each command sets THR
        public bool SpuriousThr { get; set; }
        // Turning the submodule off does not stop a command
        public bool DisableKeepsCommand { get; set; }
        // I2C: the command is complete before the STOP is on the wire
        public bool LateStop { get; set; }
        // I2C: a command with CONT does not send a STOP after a NAK
        public bool NoStopAfterNak { get; set; }
        // I2C: sees a NAK if a device stretches the clock in a read address
        public bool ReadNakAfterStretch { get; set; }

        private void Command(uint value)
        {
            var command = value & 0x1F;
            var size = value >> 8 & 0xFFF;
            var offsets = (int)(value >> 5 & 3);
            var isSpi = (regs[SUBMODCTRL] & 1) != 0;
            string reason = null;
            if(active)
            {
                reason = "another one is active";
            }
            else if(command != Write && command != Read)
            {
                reason = "it is unknown";
            }
            else if((regs[SUBMODCTRL] & 0x11) == 0 || (regs[SUBMODCTRL] & 0x11) == 0x11)
            {
                reason = "not exactly one submodule is on";
            }
            else if(Divider == 0)
            {
                reason = "there is no IO clock";
            }
            else if((regs[DMACFG] & 1) != 0)
            {
                reason = "DMA is on, which the model does not have";
            }
            else if((regs[FIFOCTRL] & 2) == 0)
            {
                reason = "the FIFO is in reset";
            }
            else if(command == Write && size != 0 && output.Count == 0)
            {
                reason = "the write FIFO is empty";
            }
            if(reason != null)
            {
                this.Log(LogLevel.Error, "Command 0x{0:X} not executed, {1}", value, reason);
                Raise(ICMD);
                return;
            }

            if(!IsIdle)
            {
                this.Log(LogLevel.Error, "Command before the state machine is idle");
            }
            if(regs[DCX] != 0)
            {
                this.Log(LogLevel.Error, "Command with DCX 0x{0:X}", regs[DCX]);
            }
            if(command == Read && size == 0)
            {
                this.Log(LogLevel.Error, "Read of 0 bytes, it never ends (ERR008)");
            }
            connected = CheckPads(isSpi);
            regs[CMD] = value;
            Commands++;
            left = size;
            active = true;
            visibleAt = clock.Now + Lag(StartLag);
            if(SpuriousThr)
            {
                Raise(THR);
            }
            IEnumerable<uint> next;
            if(isSpi)
            {
                if((regs[MSPICFG] & 0x30000) != 0)
                {
                    this.Log(LogLevel.Error, "Flow control is not supported");
                }
                if(offsets != 0 && command == Write && FullDuplex)
                {
                    this.Log(LogLevel.Error, "Offset bytes with FULLDUP, their effect on the FIFO is not documented");
                }
                next = RunSpi(command == Write, size, offsets);
            }
            else
            {
                CheckI2C(size);
                next = RunI2C(command == Write, size, offsets, (value & 0x80) != 0);
            }
            // With LateStop the one before may still be busy with its STOP
            var rest = run;
            run = (rest == null ? next : Finish(rest).Concat(next)).GetEnumerator();
            if(rest == null)
            {
                clock.Start(engine, Divider);
            }
        }

        private bool CheckPads(bool isSpi)
        {
            var function = isSpi ? spiFunction : i2cFunction;
            var good = true;
            foreach(var pad in isSpi ? new[] { clockPad, dataPad, outPad } : new[] { clockPad, dataPad })
            {
                if(gpio.Function(pad) != function)
                {
                    this.Log(LogLevel.Error, "Pad {0} has function {1}, not {2}", pad, gpio.Function(pad), function);
                    good = false;
                }
                else if(pad != outPad && !gpio.InputOpen(pad))
                {
                    this.Log(LogLevel.Error, "The input of pad {0} is off", pad);
                    good = false;
                }
            }
            return good;
        }

        private void CheckI2C(uint size)
        {
            // Table 394
            var delays = regs[MI2CCFG] & 0x1FFFF07;
            var config = regs[CLKCFG];
            if(!((config == 0x773B1201 && delays == 0x03F000) || (config == 0x1D0E1201 && delays == 0x03F200)
                || (config == 0x06031301 && delays == 0x213000)))
            {
                this.Log(LogLevel.Error, "CLKCFG 0x{0:X} with MI2CCFG 0x{1:X} is not in the table of I2C settings",
                    config, regs[MI2CCFG]);
            }
            if(size > 512)
            {
                this.Log(LogLevel.Error, "I2C transfer of {0} bytes, the limit is 512", size);
            }
            if(regs[DEVCFG] > 0x7F)
            {
                this.Log(LogLevel.Error, "0x{0:X} is not a 7 bit address", regs[DEVCFG]);
            }
        }

        // Both run in steps. Each step returns the time to the next one in cycles of 48 MHz, or Wait.

        private IEnumerable<uint> RunSpi(bool isWrite, uint size, int offsets)
        {
            foreach(var value in Offsets(offsets))
            {
                yield return 8 * Divider;
                Exchange(value, false);
            }
            var capture = !isWrite || FullDuplex;
            var endless = !isWrite && size == 0;
            for(; left != 0 || endless; left = (left - 1) & 0xFFF)
            {
                while((isWrite && output.Count == 0) || (capture && received.Count >= Depth))
                {
                    yield return WaitForFifo();
                }
                var value = isWrite ? output.Dequeue() : (byte)0; // MOSI is low in a read
                yield return 8 * Divider;
                var answer = Exchange(value, (regs[MSPICFG] & 0x800000) != 0);
                if(capture)
                {
                    Receive(answer);
                }
                CheckThreshold(isWrite);
            }
            Complete(isWrite ? size : 0);
        }

        private byte Exchange(byte value, bool lsbFirst)
        {
            if(!connected)
            {
                return 0;
            }
            var onWire = lsbFirst ? Reverse(value) : value;
            var answer = (byte)0xFF;
            var selected = Devices.Where(x => x.Selected).ToList();
            if(gpio.IsConnected(dataPad, outPad))
            {
                answer = onWire;
                if(selected.Any(x => !x.ListenOnly))
                {
                    this.Log(LogLevel.Error, "MISO is wired to MOSI and driven by a device");
                }
            }
            else if(Devices.Count != 0 && selected.Count != 1)
            {
                Devices[0].Log(LogLevel.Error, "Clocked with {0} devices selected", selected.Count);
            }
            var rate = (uint)(Apollo3_Clock.TicksPerSecond / Divider);
            foreach(var device in selected)
            {
                var reply = device.Exchange(onWire, rate, regs[MSPICFG] & 3, lsbFirst);
                answer &= device.ListenOnly ? (byte)0xFF : reply;
            }
            return lsbFirst ? Reverse(answer) : answer;
        }

        private IEnumerable<uint> RunI2C(bool isWrite, uint size, int offsets, bool hold)
        {
            var address = (byte)(regs[DEVCFG] << 1);
            acknowledged = true;
            if(isWrite || offsets != 0)
            {
                foreach(var t in Start().Concat(Send(address)))
                {
                    yield return t;
                }
                // Seen on real parts: the NAK to a write of nothing but the address gets lost if a device stretches it
                acknowledged |= stretched && size == 0 && offsets == 0;
                foreach(var value in Offsets(offsets))
                {
                    foreach(var t in acknowledged ? Send(value) : Nothing)
                    {
                        yield return t;
                    }
                }
            }
            if(!isWrite && acknowledged)
            {
                foreach(var t in Start().Concat(Send((byte)(address | 1))))
                {
                    yield return t;
                }
                acknowledged &= !(stretched && ReadNakAfterStretch);
            }
            var endless = !isWrite && size == 0;
            for(; acknowledged && (left != 0 || endless); left = (left - 1) & 0xFFF)
            {
                while(isWrite ? output.Count == 0 : received.Count >= Depth)
                {
                    yield return WaitForFifo();
                }
                if(isWrite)
                {
                    foreach(var t in Send(output.Dequeue()))
                    {
                        yield return t;
                    }
                }
                else
                {
                    uint value = 0;
                    for(var i = 0; i < 9; i++)
                    {
                        foreach(var t in Clock(i < 8 || left == 1))
                        {
                            yield return t;
                        }
                        value = value << 1 | (sampled ? 1u : 0);
                    }
                    Receive((byte)(value >> 1));
                }
                CheckThreshold(isWrite);
            }
            if(!acknowledged)
            {
                Raise(NAK);
            }
            var stop = !hold || (!acknowledged && !NoStopAfterNak);
            if(LateStop || !stop)
            {
                Complete(isWrite && acknowledged ? size : 0);
            }
            if(stop)
            {
                PullData(true);
                yield return Divider;
                PullClock(false);
                while(!ClockLevel)
                {
                    yield return Wait;
                }
                yield return Divider;
                PullData(false);
                yield return Divider;
                if(!LateStop)
                {
                    Complete(isWrite && acknowledged ? size : 0);
                }
            }
        }

        private IEnumerable<uint> Start()
        {
            if(pullClock) // held with CONT or after the offset
            {
                PullData(false);
                yield return Divider;
                PullClock(false);
            }
            while(!ClockLevel)
            {
                yield return Wait;
            }
            yield return Divider;
            PullData(true);
            yield return Divider;
            PullClock(true);
            stretched = false;
        }

        private IEnumerable<uint> Send(byte value)
        {
            for(var i = 8; i >= 0; i--)
            {
                foreach(var t in Clock(i == 0 || (value >> (i - 1) & 1) != 0))
                {
                    yield return t;
                }
            }
            acknowledged = !sampled;
        }

        // One bit. SCL is low before and after it.
        private IEnumerable<uint> Clock(bool data)
        {
            PullData(!data);
            yield return Divider;
            PullClock(false);
            while(!ClockLevel)
            {
                stretched = true;
                yield return Wait;
            }
            yield return Divider;
            sampled = DataLevel;
            PullClock(true);
        }

        private IEnumerable<byte> Offsets(int count)
        {
            var value = regs[OFFSETHI] << 8 | regs[CMD] >> 24;
            for(var i = count - 1; i >= 0; i--)
            {
                yield return (byte)(value >> (i * 8));
            }
        }

        private static IEnumerable<uint> Finish(IEnumerator<uint> rest)
        {
            while(rest.MoveNext())
            {
                yield return rest.Current;
            }
        }

        private void Receive(byte value)
        {
            if(left == 1)
            {
                last = value; // goes into the FIFO after EndLag
            }
            else
            {
                received.Enqueue(value);
            }
        }

        // The wire is done. The rest of a word that was sent in part is dropped.
        private void Complete(uint sent)
        {
            for(; sent % 4 != 0 && output.Count != 0; sent++)
            {
                output.Dequeue();
            }
            ending = true;
            settledAt = clock.Now + Lag(EndLag);
            if(!LateFifo)
            {
                FinishReceive();
            }
            Raise(CMDCMP);
        }

        private void Settle()
        {
            if(ending && clock.Now >= settledAt)
            {
                ending = active = false;
            }
            if(!active && clock.Now >= settledAt + FifoLagMicros * Apollo3_Clock.TicksPerMicro)
            {
                FinishReceive();
            }
        }

        private void FinishReceive()
        {
            if(last.HasValue)
            {
                received.Enqueue(last.Value);
                last = null;
                while(received.Count % 4 != 0)
                {
                    received.Enqueue(0);
                }
            }
        }

        private void Push(uint value)
        {
            if(active && !ending && (regs[CMD] & 0x1F) == Read)
            {
                this.Log(LogLevel.Error, "Write to the FIFO during a read");
                Raise(IACC);
            }
            if((regs[FIFOCTRL] & 2) == 0)
            {
                this.Log(LogLevel.Error, "Write to the FIFO while it is in reset");
                return;
            }
            if(output.Count > Depth - 4)
            {
                this.Log(LogLevel.Error, "Write to the full FIFO");
                Raise(FOVFL | IACC);
                return;
            }
            for(var i = 0; i < 4; i++)
            {
                output.Enqueue((byte)(value >> (i * 8)));
            }
            FifoChanged();
        }

        private uint Pop(bool remove)
        {
            if(active && !ending && (regs[CMD] & 0x1F) == Write && !FullDuplex)
            {
                this.Log(LogLevel.Error, "Read from the FIFO during a write");
                Raise(IACC);
            }
            if(received.Count < 4)
            {
                this.Log(LogLevel.Error, "Read from the FIFO with {0} bytes in it", received.Count);
                Raise(FUNDFL | IACC);
                return 0;
            }
            var value = received.Take(4).Select((x, i) => (uint)x << (i * 8)).Aggregate((x, y) => x | y);
            for(var i = 0; remove && i < 4; i++)
            {
                received.Dequeue();
            }
            FifoChanged();
            return value;
        }

        private void FifoChanged()
        {
            if(waitForFifo)
            {
                waitForFifo = false;
                clock.Start(engine, Divider);
            }
        }

        private void CheckThreshold(bool isWrite)
        {
            var level = regs[FIFOTHR] >> (isWrite ? 8 : 0) & 0x3F;
            if(level != 0 && (isWrite ? Depth - output.Count : received.Count) >= level)
            {
                Raise(THR);
            }
        }

        private uint WaitForFifo()
        {
            Pauses++;
            waitForFifo = true;
            return Wait;
        }

        private void Step()
        {
            if(run == null)
            {
                return;
            }
            if(!run.MoveNext())
            {
                run = null;
            }
            else if(run.Current != Wait)
            {
                clock.Start(engine, run.Current);
            }
            else if(!waitForFifo)
            {
                waitForClock = true;
                PadsChanged();
            }
        }

        private void PadsChanged()
        {
            var function = (regs[SUBMODCTRL] & 1) != 0 ? spiFunction : i2cFunction;
            if(connected && run != null && (gpio.Function(clockPad) != function || gpio.Function(dataPad) != function))
            {
                connected = false;
                if(!IsStuck && !gpio.InReset)
                {
                    this.Log(LogLevel.Error, "Pads taken away during a transfer");
                }
            }
            if(waitForClock && ClockLevel)
            {
                waitForClock = false;
                clock.Start(engine, 1);
            }
        }

        private void WriteSubmodules(uint value)
        {
            value = (value & 0x11) | 0x20;
            if((value & 0x11) == 0x11)
            {
                this.Log(LogLevel.Error, "Both submodules turned on");
            }
            if(value == regs[SUBMODCTRL])
            {
                return;
            }
            if(run != null && !IsStuck)
            {
                this.Log(LogLevel.Error, "Submodule switched during a transfer");
            }
            regs[SUBMODCTRL] = value;
            lastWasSpi = (value & 0x11) == 0 ? lastWasSpi : (value & 1) != 0;
            idleAt = clock.Now + Lag(StartLag);
            if(!(DisableKeepsCommand && active))
            {
                Stop();
                // The worse order if the transfer was cut off with SDA low
                PullClock(false);
                PullData(false);
            }
            gpio.Evaluate();
        }

        // The FIFO reset needs a running IO clock, which is gated unless IOCLKON is set. The HAL waits for 6 bits, with
        // a delay that can be a little short.
        private void WriteResetRelated(long register, uint value)
        {
            var now = clock.Now;
            if(InFifoReset)
            {
                clockedInReset += now - resetSince;
            }
            var released = register == FIFOCTRL && (regs[FIFOCTRL] & 2) == 0 && (value & 2) != 0;
            if(register == FIFOCTRL && (regs[FIFOCTRL] & 2) != 0)
            {
                clockedInReset = 0;
                if((value & 2) == 0 && run != null)
                {
                    this.Log(LogLevel.Error, "FIFO reset during a command");
                }
            }
            if(released && clockedInReset >= (lastWasSpi ? 5u : 11u) * Divider && Divider != 0)
            {
                output.Clear();
                received.Clear();
                last = null;
            }
            else if(released && output.Count + received.Count != 0)
            {
                this.Log(LogLevel.Error, "FIFO reset with only {0} cycles of IO clock, it keeps {1} and {2} bytes",
                    Divider == 0 ? 0 : clockedInReset / Divider, output.Count, received.Count);
            }
            regs[register] = value;
            resetSince = now;
        }

        private void PowerChanged()
        {
            var on = power.IsEnabled(powerBit);
            if(wasOn && !on && run != null && !IsStuck)
            {
                this.Log(LogLevel.Error, "Power turned off during a transfer");
            }
            wasOn = on;
            if(alive && !power.IsDomainEnabled(powerBit))
            {
                alive = false;
                Stop();
                pullClock = pullData = false;
            }
            else if(!alive && power.IsDomainEnabled(powerBit))
            {
                alive = true;
                Clear();
                if(!CleanPowerUp)
                {
                    // Nothing may rely on these after power-up
                    regs[INTEN] = (uint)random.Next(0x8000);
                    regs[MSPICFG] ^= (uint)random.Next(8);
                    regs[DMACFG] = (uint)random.Next(4);
                    regs[DCX] = (uint)random.Next(0x20);
                    regs[FIFOCTRL] ^= (uint)random.Next(2);
                }
            }
            if(!power.InReset)
            {
                gpio.Evaluate();
            }
        }

        private void Clear()
        {
            Array.Clear(regs, 0, regs.Length);
            regs[FIFOCTRL] = 2;
            regs[SUBMODCTRL] = 0x20;
            regs[MSPICFG] = 0x200000;
            output.Clear();
            received.Clear();
            status = 0;
            Update();
        }

        private void Stop()
        {
            engine.Enabled = false;
            run = null;
            active = ending = waitForFifo = waitForClock = connected = false;
            last = null;
        }

        private bool Check(long offset)
        {
            if(!power.IsOn(powerBit))
            {
                this.Log(LogLevel.Error, "Access to register 0x{0:X} without power", offset);
                return false;
            }
            if(offset >= 0x414)
            {
                this.Log(LogLevel.Error, "Access to unknown register 0x{0:X}", offset);
                return false;
            }
            clock.Sync();
            Settle();
            return true;
        }

        private void PullClock(bool on)
        {
            pullClock = on;
            gpio.Evaluate();
        }

        private void PullData(bool on)
        {
            pullData = on;
            gpio.Evaluate();
        }

        private void Raise(uint bits)
        {
            status |= bits;
            Update();
        }

        private void Update()
        {
            IRQ.Set((status & regs[INTEN]) != 0);
        }

        private static byte Reverse(byte value) => (byte)Enumerable.Range(0, 8).Sum(i => (value >> i & 1) << (7 - i));

        // A line that the block is not connected to looks released
        private bool ClockLevel => gpio.Function(clockPad) != i2cFunction || gpio.Input(clockPad);
        private bool DataLevel => gpio.Function(dataPad) != i2cFunction || gpio.Input(dataPad);
        private bool SpiOn => power.IsEnabled(powerBit) && (regs[SUBMODCTRL] & 1) != 0;
        private bool FullDuplex => (regs[SUBMODCTRL] & 1) != 0 && (regs[MSPICFG] & 4) != 0;
        private bool IsStuck => waitForClock || waitForFifo;
        private bool Visible => clock.Now >= visibleAt;
        private bool IsIdle => (regs[SUBMODCTRL] & 0x11) != 0 && Divider != 0 && clock.Now >= idleAt
            && (!OnTheWire || !Visible || waitForFifo);
        private bool InFifoReset => (regs[FIFOCTRL] & 2) == 0 && (regs[IOMDBG] & 2) != 0 && Divider != 0;
        private ulong Lag(uint clocks) => Apollo3_Clock.TicksPerMicro / 2 + clocks * Divider;

        // Cycles of 48 MHz in one IO clock, 0 if it does not run. SCK is the IO clock, SCL half of it.
        private uint Divider
        {
            get
            {
                var config = regs[CLKCFG];
                uint select = config >> 8 & 7, low = config >> 16 & 0xFF, total = config >> 24;
                if((config & 1) == 0 || select == 0 || ((config & 0x1000) != 0 && low >= total))
                {
                    return 0;
                }
                return (1u << (int)(select - 1)) * ((config & 0x800) != 0 ? 3u : 1)
                    * ((config & 0x1000) != 0 ? total + 1 : 1);
            }
        }

        private uint status, left;
        private ulong visibleAt, idleAt, settledAt, resetSince, clockedInReset;
        private bool alive, wasOn, lastWasSpi, active, ending, connected, waitForFifo, waitForClock;
        private bool pullClock, pullData, stretched, sampled, acknowledged;
        private byte? last;
        private IEnumerator<uint> run;
        private readonly uint[] regs = new uint[0x414 / 4];
        private readonly Queue<byte> output = new Queue<byte>();
        private readonly Queue<byte> received = new Queue<byte>();
        private readonly Apollo3_Clock clock;
        private readonly LimitTimer engine;
        private readonly Random random;
        private readonly Apollo3_GPIO gpio;
        private readonly Apollo3_Power power;
        private readonly int powerBit, clockPad, dataPad, outPad, i2cFunction, spiFunction;

        private const int Depth = 32;
        private const uint Wait = 0, Write = 1, Read = 2;
        private const uint CMDCMP = 0x1, THR = 0x2, FUNDFL = 0x4, FOVFL = 0x8, NAK = 0x10, IACC = 0x20, ICMD = 0x40;
        private const long FIFOPTR = 0x100 / 4, FIFOTHR = 0x104 / 4, FIFOPOP = 0x108 / 4, FIFOPUSH = 0x10C / 4,
            FIFOCTRL = 0x110 / 4, INTEN = 0x200 / 4, INTSTAT = 0x204 / 4, INTCLR = 0x208 / 4, INTSET = 0x20C / 4,
            CLKCFG = 0x210 / 4, SUBMODCTRL = 0x214 / 4, CMD = 0x218 / 4, DCX = 0x21C / 4, OFFSETHI = 0x220 / 4,
            CMDSTAT = 0x224 / 4, DMACFG = 0x280 / 4, CQCFG = 0x294 / 4, STATUS = 0x2B4 / 4, MSPICFG = 0x300 / 4,
            MI2CCFG = 0x400 / 4, DEVCFG = 0x404 / 4, IOMDBG = 0x410 / 4;
        private static readonly long[] Stored = { FIFOTHR, FIFOCTRL, INTEN, CLKCFG, SUBMODCTRL, CMD, DCX, OFFSETHI,
            0x240 / 4, 0x244 / 4, DMACFG, 0x288 / 4, 0x28C / 4, 0x290 / 4, CQCFG, 0x298 / 4, 0x29C / 4, 0x2A0 / 4,
            0x2A4 / 4, 0x2A8 / 4, 0x2AC / 4, 0x2B0 / 4, MSPICFG, MI2CCFG, DEVCFG, IOMDBG };
        private static readonly long[] KeepDuringCommand = { CLKCFG, OFFSETHI, MSPICFG, MI2CCFG, DEVCFG, DMACFG };
        private static readonly IEnumerable<uint> Nothing = new uint[0];
        // SCK or SCL, MISO or SDA, MOSI
        private static readonly int[,] PadTable =
            { { 5, 6, 7 }, { 8, 9, 10 }, { 27, 25, 28 }, { 42, 43, 38 }, { 39, 40, 44 }, { 48, 49, 47 } };
    }

    // Answers each byte with the one before it, 0xA5 first. Works MSB first, so data sent LSB first is reversed here.
    // Takes data that is clocked with digital outputs as well, but does not answer it.
    public class Apollo3_SPIDevice : IGPIOReceiver
    {
        public Apollo3_SPIDevice(Apollo3_GPIO gpio, Apollo3_IOM iom, int chipSelect)
        {
            this.gpio = gpio;
            this.iom = iom;
            this.chipSelect = chipSelect;
            iom.Devices.Add(this);
            gpio.Changed += PadsChanged;
        }

        // A reset of the chip does not reach the device
        public void Reset()
        {
        }

        public void OnGPIO(int number, bool value)
        {
        }

        public byte Exchange(byte value, uint clock, uint mode, bool lsbFirst)
        {
            CheckEdges();
            if(ClockLimitHz != 0 && clock > ClockLimitHz)
            {
                this.Log(LogLevel.Error, "SCK is {0} Hz, the limit {1} Hz", clock, ClockLimitHz);
            }
            ClockHz = clock;
            Mode = (mode & 1) << 1 | mode >> 1;
            LsbFirst = lsbFirst;
            var result = answer;
            Receive(value);
            return result;
        }

        public void Clear()
        {
            received.Clear();
            Selections = 0;
        }

        public bool Selected { get; private set; }
        public uint Selections { get; private set; }
        // In hex, with a space before each selection
        public string Received => received.ToString();
        // Of the last byte. The mode has the number that Arduino uses: 1 is CPHA, 2 is CPOL.
        public uint ClockHz { get; private set; }
        public uint Mode { get; private set; }
        public bool LsbFirst { get; private set; }
        // 0: no limit
        public uint ClockLimitHz { get; set; }
        // Records, but does not drive MISO
        public bool ListenOnly { get; set; }

        // For the model of a real chip: called on each change of chip select, returns the answer to the first byte
        protected virtual byte ChipSelect(bool selected) => 0xA5;

        // For the model of a real chip: returns the answer to the byte after this one
        protected virtual byte NextAnswer(byte value) => value;

        private void PadsChanged()
        {
            var selected = gpio.Driver(chipSelect) == Line.Low;
            var clock = gpio.Driver(iom.ClockPad);
            if(Selected && selected && clock != lastClock && !gpio.InReset)
            {
                if(gpio.Function(iom.ClockPad) == 3 && (gpio.SwitchedPads >> iom.ClockPad & 1) == 0
                    && lastClock != Line.None && clock != Line.None)
                {
                    ClockedByHand();
                }
                else
                {
                    this.Log(LogLevel.Error, "SCK goes from {0} to {1} outside of a transfer while selected",
                        lastClock, clock);
                }
            }
            lastClock = clock;
            if(selected == Selected)
            {
                return;
            }
            if(iom.OnTheWire && !gpio.InReset)
            {
                this.Log(LogLevel.Error, "Chip select changes during a transfer");
            }
            Selected = selected;
            edges = gpio.InReset ? 0 : edges;
            CheckEdges();
            var first = ChipSelect(selected);
            if(selected)
            {
                Selections++;
                received.Append(' ');
                answer = first;
            }
        }

        // Samples MOSI at the first edge of each clock
        private void ClockedByHand()
        {
            if(edges++ % 2 == 0)
            {
                shift = (byte)(shift << 1 | (gpio.Level(iom.OutPad) ? 1 : 0));
            }
            if(edges % 16 == 0)
            {
                Receive(shift);
            }
        }

        private void CheckEdges()
        {
            if(edges % 16 != 0)
            {
                this.Log(LogLevel.Error, "{0} edges of SCK outside of a transfer while selected", edges);
            }
            edges = 0;
        }

        private void Receive(byte value)
        {
            received.Append(value.ToString("X2"));
            answer = NextAnswer(value);
        }

        private Line lastClock;
        private byte answer, shift;
        private int edges;
        private readonly StringBuilder received = new StringBuilder();
        private readonly Apollo3_GPIO gpio;
        private readonly Apollo3_IOM iom;
        private readonly int chipSelect;
    }
}

namespace Antmicro.Renode.Peripherals.I2C
{
    // Where a device stretches the clock: before or after the acknowledge bit
    public enum StretchPhase
    {
        Address,
        AfterAddress,
        Data,
        AfterData,
        AfterNak
    }

    // 256 registers with auto increment. The first byte of a write is the register number.
    public class Apollo3_I2CDevice : IPeripheral
    {
        public Apollo3_I2CDevice()
        {
            for(var i = 0; i < 256; i++)
            {
                registers[i] = (byte)(i * 7 + 3);
            }
        }

        public void Reset()
        {
        }

        public void Begin()
        {
            written = 0;
        }

        // Returns false for a NAK
        public bool Write(byte value)
        {
            if(written++ == NakAfter)
            {
                return false;
            }
            if(written == 1)
            {
                pointer = value;
            }
            else
            {
                registers[pointer++] = value;
            }
            return true;
        }

        public byte Read() => registers[pointer++];
        public byte GetRegister(byte number) => registers[number];
        public void SetRegister(byte number, byte value) => registers[number] = value;

        public bool Present { get; set; } = true;
        // Number of bytes after the address that get an ACK, -1 for all
        public int NakAfter { get; set; } = -1;
        // From the falling edge of SCL. uint.MaxValue is forever.
        public uint StretchMicros { get; set; }
        public StretchPhase Stretch { get; set; }
        // Stretches also on the addresses of other devices
        public bool StretchForeign { get; set; }

        private byte pointer;
        private int written;
        private readonly byte[] registers = new byte[256];
    }

    // Bus with pull-ups and devices. Follows the levels of two pads after each change, no matter who drives them.
    // A reset of the chip does not reach the bus.
    public class Apollo3_I2CBus : SimpleContainer<Apollo3_I2CDevice>, IGPIOReceiver
    {
        public Apollo3_I2CBus(IMachine machine, Apollo3_GPIO gpio, int sda, int scl) : base(machine)
        {
            this.gpio = gpio;
            sdaPad = sda;
            sclPad = scl;
            clock = gpio.Clock;
            stretch = clock.CreateTimer(this, "stretch", EndStretch);
            hold = clock.CreateTimer(this, "hold", () => HoldSclMicros = 0);
            gpio.Changed += PadsChanged;
            ExternalPullUps = true;
            disturbed = false;
        }

        public override void Reset()
        {
        }

        public void OnGPIO(int number, bool value)
        {
        }

        public void ClearTrace()
        {
            trace.Clear();
            period = 0;
            Starts = Stops = 0;
        }

        // Releases SCL if a device stretches it at the moment
        public void EndStretch()
        {
            stretch.Enabled = false;
            stretching = false;
            DriveLines();
        }

        // For example "S 42W A 05 A Sr 42R A 26 A 2D N P". A byte that a START or STOP cuts off is given with its bits.
        public string Trace => trace.ToString().Trim();
        public uint Starts { get; private set; }
        public uint Stops { get; private set; }
        // Highest rate of SCL, from one rising edge to the next
        public uint ClockHz => period == 0 ? 0 : (uint)(Apollo3_Clock.TicksPerSecond / period);
        public uint ClockLimitHz { get; set; } = 400000;

        public bool ExternalPullUps
        {
            get => pullUps;
            set
            {
                pullUps = value;
                Quietly(() =>
                {
                    gpio.PullUpOutside(sdaPad, value);
                    gpio.PullUpOutside(sclPad, value);
                });
            }
        }

        // A device holds SDA low until SCL has fallen this number of times. -1: forever, 0: releases it
        public int SdaStuckClocks
        {
            get => stuck;
            set
            {
                stuck = value;
                Quietly(DriveLines);
            }
        }

        // A device was cut off while it sends this byte and shows the first bit. It goes on with each clock, until a START.
        public uint SendingByte
        {
            get => sendingBits == 0 ? 0 : sendingByte;
            set
            {
                sendingByte = value;
                sendingBits = 8;
                Quietly(DriveLines);
            }
        }

        // SCL is low from now on for this time. -1: forever, 0: releases it
        public int HoldSclMicros
        {
            get => holdScl;
            set
            {
                holdScl = value;
                hold.Enabled = false;
                if(value > 0)
                {
                    clock.Start(hold, Micros(value));
                }
                disturbed = true;
                DriveLines();
            }
        }

        private void PadsChanged()
        {
            bool newSda = gpio.Level(sdaPad), newScl = gpio.Level(sclPad);
            var strong = gpio.Driver(sdaPad) == Line.High || gpio.Driver(sclPad) == Line.High;
            if(strong && !wasStrong)
            {
                this.Log(LogLevel.Error, "Push-pull high level on the bus");
            }
            wasStrong = strong;
            if(quiet || gpio.InReset)
            {
                disturbed |= phase != Phase.Idle || !newSda || !newScl;
                clockRose = false;
                sda = newSda;
                scl = newScl;
                return;
            }
            if(newSda != sda && newScl != scl)
            {
                this.Log(LogLevel.Error, "SDA and SCL change at the same time");
                // In the order that makes a START or STOP
                if(newScl)
                {
                    ClockChanged(true);
                    DataChanged(newSda);
                }
                else
                {
                    DataChanged(newSda);
                    ClockChanged(false);
                }
            }
            else if(newScl != scl)
            {
                ClockChanged(newScl);
            }
            else if(newSda != sda)
            {
                DataChanged(newSda);
            }
        }

        private void ClockChanged(bool high)
        {
            scl = high;
            now = Math.Max(now, clock.Now); // an edge by the CPU may be handled before an earlier one by a timer
            if(high)
            {
                if(IsBitBanged && now - lowSince < Micros(1.3))
                {
                    this.Log(LogLevel.Error, "SCL low for only {0} ns", (now - lowSince) * 1000 / Micros(1));
                }
                disturbed |= now - lowSince > Micros(5000);
                if(clockRose && phase != Phase.Idle && (period == 0 || now - roseAt < period))
                {
                    period = now - roseAt;
                    if(ClockLimitHz != 0 && ClockHz > ClockLimitHz * 1.01)
                    {
                        this.Log(LogLevel.Error, "SCL runs at {0} Hz, the limit is {1} Hz", ClockHz, ClockLimitHz);
                    }
                }
                roseAt = highSince = now;
                clockRose = true;
                sampled = sda;
                isBit = phase != Phase.Idle;
                return;
            }
            CheckHighTime("SCL");
            lowSince = now;
            if(IsPadSwitched)
            {
                this.Log(LogLevel.Error, "SCL pulled low by switching the function of a pad");
            }
            if(stuck > 0 || sendingBits > 0)
            {
                stuck -= stuck > 0 ? 1 : 0;
                sendingBits -= sendingBits > 0 ? 1 : 0;
                DriveLines();
            }
            if(isBit)
            {
                isBit = false;
                clocked = true;
                Bit(sampled);
            }
        }

        private void DataChanged(bool high)
        {
            sda = high;
            if(!scl)
            {
                return;
            }
            var name = high ? "STOP" : "START";
            now = Math.Max(now, clock.Now);
            if(IsPadSwitched && !(high && disturbed)) // a STOP is welcome after a transfer that was given up
            {
                this.Log(LogLevel.Error, "{0} made by switching the function of a pad", name);
            }
            CheckHighTime(name);
            highSince = now;
            isBit = clockRose = false;
            if(phase != Phase.Idle && high && !clocked)
            {
                this.Log(LogLevel.Error, "STOP right after START");
            }
            if(bits != 0)
            {
                trace.AppendFormat("({0} bits) ", bits);
                // Frees a device that still sends, or ends a transfer that was given up
                if(!disturbed && phase != Phase.Read)
                {
                    this.Log(LogLevel.Error, "{0} after {1} bits of a byte", name, bits);
                }
            }
            bits = sendingBits = 0;
            pullSda = false;
            if(high)
            {
                Stops++;
                trace.Append("P ");
                phase = Phase.Idle;
                disturbed = stuck != 0 || holdScl != 0;
            }
            else
            {
                Starts++;
                trace.Append(phase == Phase.Idle ? "S " : "Sr ");
                phase = Phase.Address;
                clocked = false;
            }
            DriveLines();
        }

        // Called with SCL low
        private void Bit(bool value)
        {
            if(phase == Phase.Ignore)
            {
                return;
            }
            if(bits < 8)
            {
                shift = (byte)(shift << 1 | (value ? 1 : 0));
                bits++;
                if(phase == Phase.Read)
                {
                    pullSda = bits < 8 && (sending >> (7 - bits) & 1) == 0;
                }
                else if(bits == 8)
                {
                    ByteArrived();
                }
                DriveLines();
                return;
            }
            bits = 0;
            pullSda = false;
            var wasAddress = phase == Phase.Address;
            trace.AppendFormat(wasAddress ? "{0:X2}{1} " : "{2:X2} ", shift >> 1, (shift & 1) != 0 ? "R" : "W", shift);
            trace.Append(value ? "N " : "A ");
            if(wasAddress)
            {
                phase = target != null && (shift & 1) != 0 ? Phase.Read : Phase.Write;
            }
            else if(phase == Phase.Read && value)
            {
                phase = Phase.Ignore;
            }
            if(phase == Phase.Read)
            {
                sending = target.Read();
                pullSda = (sending & 0x80) == 0;
            }
            DriveLines();
            StretchIf(value ? StretchPhase.AfterNak : wasAddress ? StretchPhase.AfterAddress : StretchPhase.AfterData);
        }

        private void ByteArrived()
        {
            if(phase == Phase.Address)
            {
                target = ChildCollection.TryGetValue(shift >> 1, out var device) && device.Present ? device : null;
                target?.Begin();
                pullSda = target != null;
                StretchIf(StretchPhase.Address);
            }
            else
            {
                pullSda = target != null && target.Write(shift);
                StretchIf(StretchPhase.Data);
            }
        }

        private void StretchIf(StretchPhase where)
        {
            var longest = ChildCollection.Values
                .Where(x => x.Present && x.Stretch == where && (x == target || x.StretchForeign))
                .Select(x => x.StretchMicros).DefaultIfEmpty().Max();
            if(longest == 0)
            {
                return;
            }
            stretching = true;
            stretch.Enabled = false;
            if(longest != uint.MaxValue)
            {
                clock.Start(stretch, Micros(longest));
            }
            DriveLines();
        }

        private void DriveLines()
        {
            var zero = sendingBits > 0 && (sendingByte >> (sendingBits - 1) & 1) == 0;
            gpio.DriveOutside(sdaPad, pullSda || stuck != 0 || zero ? Line.Low : Line.None);
            gpio.DriveOutside(sclPad, stretching || holdScl != 0 ? Line.Low : Line.None);
        }

        private void Quietly(Action action)
        {
            quiet = true;
            action();
            quiet = false;
        }

        // Standard mode for everything that is done by hand
        private void CheckHighTime(string what)
        {
            if(IsBitBanged && now - highSince < Micros(4))
            {
                this.Log(LogLevel.Error, "{0} only {1} ns after the last edge while SCL is high",
                    what, (now - highSince) * 1000 / Micros(1));
            }
        }

        private bool IsBitBanged => gpio.Function(sclPad) == 3 && pullUps;
        private bool IsPadSwitched => (gpio.SwitchedPads & (1UL << sclPad | 1UL << sdaPad)) != 0;
        private static ulong Micros(double value) => (ulong)(value * Apollo3_Clock.TicksPerMicro);

        private Phase phase;
        private bool sda, scl, sampled, isBit, clocked, clockRose, quiet, disturbed, wasStrong;
        private bool pullUps, pullSda, stretching;
        private int bits, stuck, holdScl, sendingBits;
        private uint sendingByte;
        private byte shift, sending;
        private ulong now, highSince, lowSince, roseAt, period;
        private Apollo3_I2CDevice target;
        private readonly StringBuilder trace = new StringBuilder();
        private readonly Apollo3_Clock clock;
        private readonly LimitTimer stretch, hold;
        private readonly Apollo3_GPIO gpio;
        private readonly int sdaPad, sclPad;

        private enum Phase
        {
            Idle,
            Address,
            Write,
            Read,
            Ignore
        }
    }
}

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    // Power control: storage. The status registers follow the enable registers, those of the devices with a delay.
    public class Apollo3_Power : IDoubleWordPeripheral, IKnownSize
    {
        public Apollo3_Power(IMachine machine)
        {
            clock = new Apollo3_Clock(machine, this);
            Reset();
        }

        public void Reset()
        {
            Array.Clear(regs, 0, regs.Length);
            regs[0x0C / 4] = 0x6000;
            regs[0x10 / 4] = 0xC0007FFF;
            Array.Clear(offUntil, 0, offUntil.Length);
            InReset = true;
            DevicesChanged?.Invoke();
            InReset = false;
        }

        public uint ReadDoubleWord(long offset)
        {
            switch(offset)
            {
            case 0x14: return regs[0x10 / 4] & 0x7FFF;
            case 0x18:
                clock.Sync();
                var status = 3u; // the core
                for(var i = 0; i < 14; i++)
                {
                    // An off sequence that is still running reads as on
                    var domain = Domain[i];
                    if((NeverPowersUp >> domain & 1) != 0)
                    {
                        continue;
                    }
                    if(clock.Now < offUntil[domain] || (IsDomainEnabled(i) && clock.Now >= onAt[domain]))
                    {
                        status |= 1u << domain;
                    }
                }
                return status;
            default: return regs[offset / 4];
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            if(offset != 0x08)
            {
                regs[offset / 4] = value;
                return;
            }
            clock.Sync();
            var before = Enumerable.Range(0, 14).Select(IsDomainEnabled).ToArray();
            regs[0x08 / 4] = value;
            for(var i = 0; i < 14; i++)
            {
                var domain = Domain[i];
                if(IsDomainEnabled(i) && !before[i])
                {
                    onAt[domain] = Math.Max(clock.Now, offUntil[domain]) + Lag;
                }
                else if(!IsDomainEnabled(i) && before[i])
                {
                    offUntil[domain] = Math.Max(clock.Now, onAt[domain]) + Lag;
                }
            }
            DevicesChanged?.Invoke();
        }

        // By bit of DEVPWREN
        public bool IsEnabled(int bit) => (regs[0x08 / 4] >> bit & 1) != 0;
        public bool IsDomainEnabled(int bit) =>
            Enumerable.Range(0, 14).Any(i => Domain[i] == Domain[bit] && IsEnabled(i));

        // For register accesses
        public bool IsOn(int bit)
        {
            clock.Sync();
            return IsEnabled(bit) && clock.Now >= onAt[Domain[bit]] && (NeverPowersUp >> Domain[bit] & 1) == 0;
        }

        public event Action DevicesChanged;
        public bool InReset { get; private set; }

        public long Size => 0x1000;

        // Time to turn a domain on or off. The HAL waits for 10 or 20 us.
        public uint LagMicros { get; set; } = 5;
        // Domains that stay off, as bits of DEVPWRSTATUS. 0x20 is the ADC.
        public uint NeverPowersUp { get; set; }

        private ulong Lag => LagMicros * Apollo3_Clock.TicksPerMicro;

        private readonly uint[] regs = new uint[0x400];
        // By bit of DEVPWRSTATUS
        private readonly ulong[] onAt = new ulong[9], offUntil = new ulong[9];
        private readonly Apollo3_Clock clock;
        // DEVPWREN bit to DEVPWRSTATUS bit, from the table in am_hal_pwrctrl_internal.h
        private static readonly int[] Domain = { 2, 3, 3, 3, 4, 4, 4, 2, 2, 5, 2, 6, 7, 8 };
    }

    internal static class Apollo3_Helpers
    {
        // For an ascending one-shot timer
        public static void Start(this LimitTimer timer, ulong frequency, ulong ticks)
        {
            timer.Reset();
            timer.Frequency = frequency;
            timer.Limit = ticks;
            timer.Enabled = true;
        }

        public static void Sync(this IMachine machine)
        {
            if(machine.SystemBus.TryGetCurrentCPU(out var cpu))
            {
                cpu.SyncTime();
            }
        }
    }
}

namespace Antmicro.Renode.Peripherals.Analog
{
    // Software trigger and single scans. Repeat mode, DMA, window comparator and differential inputs log an error.
    public class Apollo3_ADC : IDoubleWordPeripheral, IKnownSize
    {
        public Apollo3_ADC(IMachine machine, Apollo3_Power power)
        {
            this.machine = machine;
            IRQ = new GPIO();
            scan = new LimitTimer(machine.ClockSource, 48000000, this, "scan", limit: 1,
                direction: Direction.Ascending, workMode: WorkMode.OneShot, eventEnabled: true);
            scan.LimitReached += SlotDone;
            var enabled = false;
            power.DevicesChanged += () =>
            {
                if(power.IsEnabled(9) == enabled)
                {
                    return;
                }
                enabled = !enabled;
                if((cfg & Enable) != 0 && !power.InReset)
                {
                    this.Log(LogLevel.Error, "Power turned off while ADCEN is 1");
                }
                Reset();
            };
            Seed = 1;
            Reset();
        }

        public void Reset()
        {
            cfg = enable = status = 0;
            Array.Clear(regs, 0, regs.Length);
            Stop();
            Update();
        }

        public uint ReadDoubleWord(long offset)
        {
            if(!Check(offset))
            {
                return 0;
            }
            switch(offset)
            {
            case 0x00: return cfg;
            case 0x04: return (cfg & (Enable | LowPower)) == (Enable | LowPower) && !cold && !scan.Enabled ? 1u : 0u;
            case 0x08: return 0;
            case 0x38: return Head;
            case 0x3C:
                if(fifo.Count == 0)
                {
                    this.Log(LogLevel.Error, "Read from the empty FIFO");
                    return 0;
                }
                var value = Head;
                if((cfg & 0x1000) != 0)
                {
                    fifo.Dequeue();
                }
                return value;
            case 0x200: return enable;
            case 0x204: return status;
            default:
                if(!IsStorage(offset))
                {
                    this.Log(LogLevel.Error, "Read of unknown register 0x{0:X}", offset);
                    return 0;
                }
                return regs[offset / 4];
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            if(!Check(offset))
            {
                return;
            }
            switch(offset)
            {
            case 0x00: WriteConfig(value); return;
            case 0x08: Trigger(value); return;
            case 0x38: // pops, whatever the value
                if(fifo.Count > 0)
                {
                    fifo.Dequeue();
                }
                return;
            case 0x200: enable = value; Update(); return;
            case 0x208: status &= ~value; Update(); return;
            case 0x20C: status |= value; Update(); return;
            }
            if(!IsStorage(offset))
            {
                this.Log(LogLevel.Error, "Write to unknown register 0x{0:X}", offset);
                return;
            }
            if(offset < 0x38 && (cfg & Enable) != 0)
            {
                this.Log(LogLevel.Error, "Register 0x{0:X} written while ADCEN is 1", offset);
                return;
            }
            if(offset <= 0x28 && (value & ~0x07030F03u) != 0)
            {
                this.Log(LogLevel.Error, "Reserved bits set in slot {0}: 0x{1:X}", offset / 4 - 3, value);
            }
            if(offset == 0x280 && (value & 1) != 0)
            {
                this.Log(LogLevel.Error, "DMA is not part of this model");
            }
            regs[offset / 4] = value;
        }

        public long Size => 0x400;
        public GPIO IRQ { get; }

        // Volts at the pads of the single ended inputs: 16, 29, 11, 31, 32, 33, 34, 35, 13, 12
        public double SE0 { get => volts[0]; set => volts[0] = value; }
        public double SE1 { get => volts[1]; set => volts[1] = value; }
        public double SE2 { get => volts[2]; set => volts[2] = value; }
        public double SE3 { get => volts[3]; set => volts[3] = value; }
        public double SE4 { get => volts[4]; set => volts[4] = value; }
        public double SE5 { get => volts[5]; set => volts[5] = value; }
        public double SE6 { get => volts[6]; set => volts[6] = value; }
        public double SE7 { get => volts[7]; set => volts[7] = value; }
        public double SE8 { get => volts[8]; set => volts[8] = value; }
        public double SE9 { get => volts[9]; set => volts[9] = value; }
        // Volts of the temperature sensor, 3.38 mV per K. The default is 299.5 K with the default trims of the HAL.
        public double Temp { get; set; } = 1.023809;
        // Supply. The battery channel measures a third of it.
        public double Vddh { get; set; } = 3.3;
        // Volts at the pin ADCVREF. The module has no reference there.
        public double ExternalReference { get; set; }

        // Noise in LSB of 14 bits, 0 turns it off. The default is the typical 63.4 dB with buck converter and 1.5 V.
        public double Sigma { get; set; } = 3.9;
        public int Seed { get => seed; set { seed = value; random = new Random(value); } }
        // Part of the voltage that reaches the sampling capacitor from a source with high impedance
        public double ChargeSharing { get; set; } = 1;
        // Start of the internal reference in microseconds. With the calibration it makes 652 us at 48 MHz.
        public uint ReferenceTime { get; set; } = 518;

        private void WriteConfig(uint value)
        {
            var changed = (cfg ^ value) & ~Enable;
            var wasEnabled = (cfg & Enable) != 0;
            if(changed != 0 && wasEnabled)
            {
                this.Log(LogLevel.Error, "CFG changed from 0x{0:X} to 0x{1:X} while ADCEN is 1", cfg, value);
            }
            if((value & ~0x030F131Du) != 0)
            {
                this.Log(LogLevel.Error, "Reserved bits set in CFG: 0x{0:X}", value);
            }
            cfg = value;
            if((value & Enable) == 0)
            {
                Stop();
            }
            else if(!wasEnabled)
            {
                if(changed != 0)
                {
                    this.Log(LogLevel.Error, "ADCEN set together with other bits of CFG, they must be there before");
                }
                CheckConfig();
            }
        }

        private void CheckConfig()
        {
            if(ClockHz == 0)
            {
                this.Log(LogLevel.Error, "Enabled without a clock, CLKSEL is {0}", cfg >> 24 & 3);
            }
            if((cfg & (LowPower | 0x10)) == 0)
            {
                this.Log(LogLevel.Error, "CKMODE is 0, it must be 1 while the ADC is configured for LPMODE 0");
            }
            if((cfg & 4) != 0)
            {
                this.Log(LogLevel.Error, "Repeat mode is not part of this model");
            }
            if((cfg & 0x200) != 0 && ExternalReference == 0)
            {
                this.Log(LogLevel.Error, "External reference selected, but there is none");
            }
            for(var i = NextSlot(0); i < 8; i = NextSlot(i + 1))
            {
                if((Slot(i) & 2) != 0)
                {
                    this.Log(LogLevel.Error, "The window comparator is not part of this model");
                }
                var channel = Channel(i);
                if(channel == 10 || channel == 11 || channel == 15)
                {
                    this.Log(LogLevel.Error, "Channel {0} in slot {1} is not part of this model", channel, i);
                }
            }
        }

        private void Trigger(uint value)
        {
            if(value != 0x37)
            {
                this.Log(LogLevel.Error, "0x{0:X} written to SWT, only 0x37 is a trigger", value);
                return;
            }
            if((cfg & Enable) == 0)
            {
                this.Log(LogLevel.Error, "Trigger while ADCEN is 0");
                return;
            }
            if(scan.Enabled)
            {
                this.Log(LogLevel.Error, "Trigger lost, the last scan still runs");
                return;
            }
            current = NextSlot(0);
            if(current == 8)
            {
                this.Log(LogLevel.Error, "Trigger without an enabled slot");
                return;
            }
            if(ClockHz == 0)
            {
                return; // never converts
            }
            var external = (cfg & 0x200) != 0;
            var microseconds = cold ? (external ? 3.4 : ReferenceTime)
                : (cfg & LowPower) != 0 ? (external ? 1.52 : 65.6) : 0;
            StartSlot((ulong)(microseconds * ClockHz / 1000000) + (cold ? CalibrationCycles : 0));
            cold = false;
        }

        private void StartSlot(ulong delay)
        {
            scan.Start(ClockHz, delay + ScanCycles[Precision(current)]);
        }

        private void SlotDone()
        {
            Accumulate();
            current = NextSlot(current + 1);
            if(current < 8)
            {
                StartSlot(0);
            }
            else
            {
                Raise(2);
            }
        }

        // One measurement. The result is complete after 2 to the power of ADSEL, so after as many triggers.
        private void Accumulate()
        {
            var average = (int)(Slot(current) >> 24 & 7);
            sum[current] += Measure(Channel(current)) >> Precision(current) * 2;
            if(++samples[current] < 1 << average)
            {
                return;
            }
            var result = (sum[current] << 6) >> average;
            sum[current] = 0;
            samples[current] = 0;
            if(fifo.Count == Depth)
            {
                this.Log(LogLevel.Error, "Result of slot {0} lost, the FIFO is full", current);
                return;
            }
            fifo.Enqueue(result | (uint)current << 28);
            Raise(1u | (fifo.Count == Depth * 3 / 4 ? 4u : 0) | (fifo.Count == Depth ? 8u : 0));
        }

        private uint Measure(uint channel)
        {
            var reference = (cfg & 0x200) != 0 ? ExternalReference : (cfg & 0x100) != 0 ? 1.5 : 2.0;
            var input = channel < 10 ? ReadPad(channel) : channel == 12 ? Temp : channel == 13 ? Vddh / 3 : 0;
            var gauss = Math.Sqrt(-2 * Math.Log(1 - random.NextDouble())) * Math.Cos(2 * Math.PI * random.NextDouble());
            return (uint)Math.Max(0, Math.Min(16383, Math.Floor(input / reference * 16384 + gauss * Sigma)));
        }

        private double ReadPad(uint channel)
        {
            var pad = Pads[channel];
            var config = machine.SystemBus.ReadDoubleWord(0x40010000 + pad / 4 * 4) >> (int)(pad % 4 * 8);
            if((config & 0x38) != 0)
            {
                this.Log(LogLevel.Error, "Channel {0} measured, but pad {1} has function {2} and not 0", channel, pad,
                    config >> 3 & 7);
                return 0;
            }
            if((config & 1) != 0)
            {
                this.Log(LogLevel.Error, "Channel {0} measured with the pull-up of pad {1} on", channel, pad);
            }
            return volts[channel] * ChargeSharing;
        }

        // What ADCEN = 0 does. The interrupt status stays.
        private void Stop()
        {
            scan.Reset();
            fifo.Clear();
            Array.Clear(sum, 0, sum.Length);
            Array.Clear(samples, 0, samples.Length);
            cold = true;
        }

        private int NextSlot(int i)
        {
            while(i < 8 && (Slot(i) & 1) == 0)
            {
                i++;
            }
            return i;
        }

        private void Raise(uint bits)
        {
            status |= bits;
            Update();
        }

        private void Update()
        {
            IRQ.Set((status & enable) != 0);
        }

        private bool Check(long offset)
        {
            machine.Sync();
            // Not before DEVPWRSTATUS says so, and not after DEVPWREN is cleared
            if((machine.SystemBus.ReadDoubleWord(0x40021018) >> PowerDomain & 1) != 0
                && (machine.SystemBus.ReadDoubleWord(0x40021008) >> 9 & 1) != 0)
            {
                return true;
            }
            this.Log(LogLevel.Error, "Access to register 0x{0:X} without power", offset);
            return false;
        }

        // Slots, window limits and DMA
        private static bool IsStorage(long offset) => (offset >= 0x0C && offset < 0x38) || offset == 0x240
            || offset == 0x244 || offset == 0x280 || offset == 0x288 || offset == 0x28C || offset == 0x290;

        private uint Head => fifo.Count == 0 ? 0 : fifo.Peek() | (uint)fifo.Count << 20;
        private uint Slot(int i) => regs[3 + i];
        private uint Channel(int i) => Slot(i) >> 8 & 0xF;
        private int Precision(int i) => (int)(Slot(i) >> 16 & 3);

        // CLKSEL 1 is the HFRC, 2 is half of it. CORESEL in CLKGEN divides both.
        private ulong ClockHz
        {
            get
            {
                var select = cfg >> 24 & 3;
                return select == 1 || select == 2
                    ? 48000000 / select / ((machine.SystemBus.ReadDoubleWord(0x40004018) & 1) + 1) : 0;
            }
        }

        private uint cfg, enable, status;
        private bool cold;
        private int current, seed;
        private Random random;
        private readonly uint[] regs = new uint[0x100];
        private readonly uint[] sum = new uint[8];
        private readonly int[] samples = new int[8];
        private readonly double[] volts = new double[10];
        private readonly Queue<uint> fifo = new Queue<uint>();
        private readonly LimitTimer scan;
        private readonly IMachine machine;

        private const int Depth = 16, PowerDomain = 5;
        private const uint Enable = 1, LowPower = 8, CalibrationCycles = 6415;
        // From the start of the scan to its end, for 14, 12, 10 and 8 bits
        private static readonly uint[] ScanCycles = { 40, 28, 22, 18 };
        private static readonly uint[] Pads = { 16, 29, 11, 31, 32, 33, 34, 35, 13, 12 };
    }
}

namespace Antmicro.Renode.Peripherals.MTD
{
    // The part of the flash for the file system, and the functions of the boot ROM that erase and program it. The stubs
    // in the ROM (see apollo3.repl) store their arguments in the region "rom" and wait there. It is not on the chip.
    [AllowedTranslations(AllowedTranslation.ByteToDoubleWord | AllowedTranslation.WordToDoubleWord)]
    public class Apollo3_Flash : IDoubleWordPeripheral, IKnownSize
    {
        public Apollo3_Flash(IMachine machine, uint start, uint size)
        {
            this.machine = machine;
            this.start = start;
            data = Enumerable.Repeat(Erased, (int)size / 4).ToArray();
            programmed = new bool[size / 4];
            linePrograms = new uint[size / LineSize];
            erases = new uint[size / PageSize];
            timer = new LimitTimer(machine.ClockSource, 1000000, this, "operation", limit: 1,
                direction: Direction.Ascending, workMode: WorkMode.OneShot, eventEnabled: true);
            timer.LimitReached += Step;
            Seed = 1;
        }

        // The contents stay, but an operation that a reset cuts off leaves its page or word in a torn state
        public void Reset()
        {
            timer.Reset();
            if(busy && inside)
            {
                Tear();
            }
            if(powerLost)
            {
                var noise = new byte[0x60000];
                random.NextBytes(noise);
                machine.SystemBus.WriteBytes(noise, Sram);
            }
            busy = powerLost = false;
            awakeUntil = 0;
        }

        public uint ReadDoubleWord(long offset)
        {
            if((busy || !Powered) && machine.SystemBus.TryGetCurrentCPU(out _))
            {
                this.Log(LogLevel.Error, "Read of 0x{0:X} while the flash is {1}", start + offset,
                    busy ? "busy" : "off");
            }
            return data[offset / 4];
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            if(machine.SystemBus.TryGetCurrentCPU(out _))
            {
                this.Log(LogLevel.Error, "Write to 0x{0:X}, only the boot ROM can change the flash", start + offset);
                return;
            }
            data[offset / 4] = value;
            programmed[offset / 4] = value != Erased;
        }

        [ConnectionRegion("rom")]
        public uint ReadResult(long offset)
        {
            machine.Sync();
            return offset == 0x18 ? (busy ? 1u : 0u) : result;
        }

        [ConnectionRegion("rom")]
        public void WriteArgument(long offset, uint value)
        {
            machine.Sync();
            switch(offset)
            {
            case 0x10: Start(true, value); break;
            case 0x14: Start(false, value); break;
            default: args[offset / 4] = value; break;
            }
        }

        // The HAL writes 0xC3 to 0x40014014 before it calls the ROM. Not in the datasheet.
        [ConnectionRegion("wake")]
        public uint ReadWake(long offset)
        {
            this.Log(LogLevel.Error, "Read of unknown register 0x{0:X}", 0x40014000 + offset);
            return 0;
        }

        [ConnectionRegion("wake")]
        public void WriteWake(long offset, uint value)
        {
            if(offset != 0x14 || value != 0xC3)
            {
                this.Log(LogLevel.Error, "0x{0:X} written to unknown register 0x{1:X}", value, 0x40014000 + offset);
                return;
            }
            machine.Sync();
            awakeUntil = Now + AwakeTime;
        }

        // Pages are counted from the start of the area, like the blocks of the file system
        public uint Erases(int page) => erases[page];

        // Stands for the data of an earlier firmware
        public void FillWithNoise()
        {
            var noise = new byte[data.Length * 4];
            random.NextBytes(noise);
            SetContents(noise);
        }

        public void Save(string path)
        {
            var bytes = new byte[data.Length * 4];
            Buffer.BlockCopy(data, 0, bytes, 0, bytes.Length);
            File.WriteAllBytes(path, bytes);
        }

        public void Load(string path) => SetContents(File.ReadAllBytes(path));

        public long Size => data.Length * 4;

        // Calls of the ROM that started, with the next two as their parts
        public uint Operations { get; private set; }
        public uint EraseOperations { get; private set; }
        public uint ProgramOperations { get; private set; }
        public uint WordsProgrammed { get; private set; }
        public uint PowerLosses { get; private set; }

        // In microseconds. The datasheet has 15 ms typical and 20 ms maximum for a page, and nothing for a word.
        public uint EraseTime { get; set; } = 20000;
        public uint ProgramTime { get; set; } = 16;

        // The n-th word or page from now is left half done, the RAM is lost and the machine resets. 0 is off.
        public uint FailAfter { get; set; }
        // Erase and program of this page end with the timeout codes of the ROM. -1 is off.
        public int BadPage { get; set; } = -1;
        public int Seed { get => seed; set { seed = value; random = new Random(value); } }

        private void Start(bool erase, uint primask)
        {
            erasing = erase;
            done = 0;
            if((primask & 1) == 0)
            {
                this.Log(LogLevel.Error, "Flash operation with interrupts on, their handlers are in the flash");
            }
            if(!Powered)
            {
                this.Log(LogLevel.Error, "Flash operation while the flash is off");
            }
            if(Now > awakeUntil)
            {
                this.Log(LogLevel.Error, "Flash operation without the wake-up that the HAL does first");
            }
            address = erase ? args[1] << 19 | args[2] << 13 : args[2];
            result = erase ? CheckErase() : CheckProgram();
            if(result != 0)
            {
                this.Log(LogLevel.Error, "{0} rejected with code {1}, arguments 0x{2:X}, 0x{3:X}, 0x{4:X}, 0x{5:X}",
                    erase ? "Erase" : "Program", result, args[0], args[1], args[2], args[3]);
                return;
            }
            var length = erase ? PageSize : args[3] * 4;
            inside = address >= start && address + length <= start + Size;
            if(!inside)
            {
                // Takes its time but changes nothing, so that the firmware lives on to print something
                this.Log(LogLevel.Error, "{0} of 0x{1:X} to 0x{2:X}, outside of the file system: {3}",
                    erase ? "Erase" : "Program", address, address + length - 1,
                    address < start ? "firmware or bootloader" : "RAK's data");
            }
            else if(erase)
            {
                erases[Page]++;
            }
            else
            {
                CountPrograms();
            }
            Operations++;
            EraseOperations += erase ? 1u : 0;
            ProgramOperations += erase ? 0 : 1u;
            busy = true;
            timer.Start(1000000, erase ? EraseTime : ProgramTime);
        }

        private uint CheckErase() => args[0] != Key ? 1u : args[1] > 1 ? 2u : args[2] > 63 ? 3u : 0;

        private uint CheckProgram()
        {
            ulong source = args[1], words = args[3];
            if(args[0] != Key)
            {
                return 1;
            }
            if(address % 4 != 0 || address >= FlashSize)
            {
                return 2;
            }
            if(words == 0 || address + words * 4 > FlashSize)
            {
                return 3;
            }
            // The ROM cannot read the last word of the RAM
            return source % 4 != 0 || source < Sram || source + words * 4 > Sram + 0x60000 - 4 ? 4u : 0;
        }

        // Limits between two erases: the HAL allows to clear a bit once, the datasheet 160 words per line of 512 bytes.
        // A complete line in one call counts as 60.
        private void CountPrograms()
        {
            var first = (address - start) / 4;
            var end = first + args[3];
            for(var i = first; i < end; i++)
            {
                if(programmed[i])
                {
                    this.Log(LogLevel.Error, "Word at 0x{0:X} programmed again without an erase", start + i * 4);
                    break;
                }
            }
            for(var line = first / LineWords; line * LineWords < end; line++)
            {
                var words = Math.Min(end, (line + 1) * LineWords) - Math.Max(first, line * LineWords);
                linePrograms[line] += words == LineWords ? 60 : words;
                if(linePrograms[line] > 160)
                {
                    this.Log(LogLevel.Error, "{0} programs in the line at 0x{1:X} since its erase", linePrograms[line],
                        start + line * LineSize);
                }
            }
        }

        // The end of an erase or of one word
        private void Step()
        {
            if(FailAfter != 0 && --FailAfter == 0)
            {
                this.Log(LogLevel.Warning, "Power loss at 0x{0:X}", address + done * 4);
                PowerLosses++;
                powerLost = true;
                machine.RequestReset(); // busy until then, and Reset() does the rest
                return;
            }
            if(inside && Page == BadPage)
            {
                result = erasing ? 4u : 6u;
            }
            else if(inside && erasing)
            {
                ForPage(i => Erased);
            }
            else if(inside)
            {
                data[Word] &= machine.SystemBus.ReadDoubleWord(args[1] + done * 4);
                programmed[Word] = true;
                WordsProgrammed++;
            }
            if(!erasing && result == 0 && ++done < args[3])
            {
                timer.Start(1000000, ProgramTime);
                return;
            }
            busy = false;
            awakeUntil = Now + AwakeTime;
        }

        private void Tear()
        {
            if(erasing)
            {
                var progress = random.NextDouble();
                ForPage(i => data[i] | Enumerable.Range(0, 32).Where(b => random.NextDouble() < progress)
                    .Aggregate(0u, (bits, b) => bits | 1u << b));
                return;
            }
            data[Word] &= (uint)random.Next(1 << 16) << 16 | (uint)random.Next(1 << 16);
            programmed[Word] = true;
        }

        private void ForPage(Func<uint, uint> value)
        {
            for(var i = (uint)Page * PageSize / 4; i < ((uint)Page + 1) * PageSize / 4; i++)
            {
                data[i] = value(i);
                programmed[i] = data[i] != Erased;
                linePrograms[i / LineWords] = 0;
            }
        }

        private void SetContents(byte[] bytes)
        {
            if(bytes.Length != Size)
            {
                throw new ArgumentException("The contents must have " + Size + " bytes");
            }
            Buffer.BlockCopy(bytes, 0, data, 0, bytes.Length);
            Array.Clear(linePrograms, 0, linePrograms.Length);
            for(var i = 0; i < data.Length; i++)
            {
                programmed[i] = data[i] != Erased;
                linePrograms[i / LineWords] += programmed[i] ? 1u : 0;
            }
        }

        private uint Word => (address - start) / 4 + done;
        private int Page => (int)(Word * 4 / PageSize);
        // The upper half of the flash, in MEMPWRSTATUS
        private bool Powered => (machine.SystemBus.ReadDoubleWord(0x40021014) & 0x4000) != 0;
        private double Now => machine.ElapsedVirtualTime.TimeElapsed.TotalMicroseconds;

        private bool busy, erasing, inside, powerLost;
        private uint address, done, result;
        private double awakeUntil;
        private int seed;
        private Random random;
        private readonly uint start;
        private readonly uint[] args = new uint[4];
        private readonly uint[] data, linePrograms, erases;
        private readonly bool[] programmed;
        private readonly LimitTimer timer;
        private readonly IMachine machine;

        private const uint Erased = 0xFFFFFFFF, Key = 0x12344321;
        private const uint PageSize = 8192, LineSize = 512, LineWords = LineSize / 4;
        private const uint FlashSize = 0x100000, Sram = 0x10000000;
        // Microseconds from the wake-up, or from the last operation, to the next operation. The HAL waits 10.
        private const double AwakeTime = 100;
    }
}
