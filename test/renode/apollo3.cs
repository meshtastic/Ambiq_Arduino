// SPDX-License-Identifier: LGPL-2.1-or-later
// Apollo3 peripherals for Renode, written from the datasheet and the register descriptions.
using System;
using System.Collections.Generic;
using System.Linq;
using Antmicro.Renode.Core;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.Bus;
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
            enable = status = 0;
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
            case 0x308: status &= ~value; Update(); break;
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

        private uint config, enable, status, matches;
        private readonly uint[] compareValue = new uint[8];
        private readonly LimitTimer[] compare = new LimitTimer[8];
        private readonly LimitTimer counter;
        private readonly IMachine machine;

        private static readonly ulong[] Frequencies = { 0, 3000000, 187500, 32768, 16384, 1024, 1024 };
        private const ulong Modulus = 1UL << 32, Steps = 256;
        private const uint Freeze = 0x80000000, Clear = 0x40000000;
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

        private bool Powered => (machine.SystemBus.ReadDoubleWord(0x40021008) >> powerBit & 1) != 0;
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
    // Pad lock, output latch, input enable and edge interrupts. No pull-ups and no other pad functions.
    public class Apollo3_GPIO : BaseGPIOPort, IDoubleWordPeripheral, IKnownSize
    {
        public Apollo3_GPIO(IMachine machine) : base(machine, 50)
        {
            IRQ = new GPIO();
            Reset();
        }

        public override void Reset()
        {
            base.Reset();
            Array.Clear(regs, 0, regs.Length);
            for(var i = 0; i < 13; i++)
            {
                regs[i] = 0x18181818;
            }
            regs[5] = 0x18180202; // SWD
            latch = enable = status = 0;
            unlocked = false;
            IRQ.Unset();
        }

        public override void OnGPIO(int number, bool value)
        {
            var before = State[number];
            base.OnGPIO(number, value);
            // As eIntDir in the HAL: 0 rising, 1 falling, 2 none, 3 both
            var direction = ((Cfg(number) >> 3) & 1) | ((Cfg(number) & 1) << 1);
            if(before != value && (direction == 3 || direction == (value ? 0u : 1u)))
            {
                status |= 1UL << number;
                Update();
            }
        }

        public uint ReadDoubleWord(long offset)
        {
            switch(offset)
            {
            case 0x60: return unlocked ? 1u : 0u;
            case 0x80: return (uint)Levels;
            case 0x84: return (uint)(Levels >> 32);
            case 0x88: return (uint)latch;
            case 0x8C: return (uint)(latch >> 32);
            case 0x200: return (uint)enable;
            case 0x204: return (uint)status;
            case 0x210: return (uint)(enable >> 32);
            case 0x214: return (uint)(status >> 32);
            default: return regs[offset / 4];
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            ulong low = value, high = (ulong)value << 32;
            switch(offset)
            {
            case 0x60: unlocked = value == 0x73; return;
            case 0x88: latch = (latch & ~LowMask) | low; break;
            case 0x8C: latch = (latch & LowMask) | high; break;
            case 0x90: latch |= low; break;
            case 0x94: latch |= high; break;
            case 0x98: latch &= ~low; break;
            case 0x9C: latch &= ~high; break;
            case 0x200: enable = (enable & ~LowMask) | low; break;
            case 0x208: status &= ~low; break;
            case 0x20C: status |= low; break;
            case 0x210: enable = (enable & LowMask) | high; break;
            case 0x218: status &= ~high; break;
            case 0x21C: status |= high; break;
            default:
                if((offset < 0x60 || (offset >= 0xE0 && offset < 0x114)) && !unlocked)
                {
                    this.Log(LogLevel.Error, "Pad register 0x{0:X} written while locked", offset);
                    return;
                }
                regs[offset / 4] = value;
                break;
            }
            Update();
        }

        public long Size => 0x400;
        public GPIO IRQ { get; }

        private void Update()
        {
            for(var i = 0; i < 50; i++)
            {
                Connections[i].Set((Cfg(i) & 6) != 0 && ((latch >> i) & 1) != 0);
            }
            IRQ.Set((status & enable) != 0);
        }

        private ulong Levels
        {
            get
            {
                var result = 0UL;
                for(var i = 0; i < 50; i++)
                {
                    var inputEnabled = ((regs[i / 4] >> (i % 4 * 8)) & 2) != 0;
                    var level = (Cfg(i) & 6) != 0 ? ((latch >> i) & 1) != 0 : State[i];
                    if(inputEnabled && level)
                    {
                        result |= 1UL << i;
                    }
                }
                return result;
            }
        }

        private uint Cfg(int pin) => (regs[0x10 + pin / 8] >> (pin % 8 * 4)) & 0xF;

        private ulong latch, enable, status;
        private bool unlocked;
        private readonly uint[] regs = new uint[0x100];
        private const ulong LowMask = 0xFFFFFFFF;
    }
}

namespace Antmicro.Renode.Peripherals.Miscellaneous
{
    // Power control: storage, with the status registers following the enable registers
    public class Apollo3_Power : IDoubleWordPeripheral, IKnownSize
    {
        public Apollo3_Power()
        {
            Reset();
        }

        public void Reset()
        {
            Array.Clear(regs, 0, regs.Length);
            regs[0x0C / 4] = 0x6000;
            regs[0x10 / 4] = 0xC0007FFF;
        }

        public uint ReadDoubleWord(long offset)
        {
            switch(offset)
            {
            case 0x14: return regs[0x10 / 4] & 0x7FFF;
            case 0x18:
                var status = 0u;
                for(var i = 0; i < 14; i++)
                {
                    if((regs[0x08 / 4] >> i & 1) != 0)
                    {
                        status |= 1u << Domain[i];
                    }
                }
                return status;
            default: return regs[offset / 4];
            }
        }

        public void WriteDoubleWord(long offset, uint value)
        {
            regs[offset / 4] = value;
        }

        public long Size => 0x1000;

        private readonly uint[] regs = new uint[0x400];
        // DEVPWREN bit to DEVPWRSTATUS bit, from the table in am_hal_pwrctrl_internal.h
        private static readonly int[] Domain = { 2, 3, 3, 3, 4, 4, 4, 2, 2, 5, 2, 6, 7, 8 };
    }
}
