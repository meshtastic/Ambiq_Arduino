// SPDX-License-Identifier: LGPL-2.1-or-later
// Semtech SX1262 for Renode, written from the datasheet DS.SX1261-2.W.APP rev 2.2 (time on air from rev 2.1). Needs
// apollo3.cs. LoRa only. Where the datasheet is silent the model is stricter than the chip, and each host mistake it
// can see is logged as an error.
using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using Antmicro.Renode.Core;
using Antmicro.Renode.Exceptions;
using Antmicro.Renode.Logging;
using Antmicro.Renode.Peripherals.GPIOPort;
using Antmicro.Renode.Peripherals.SPI;
using Antmicro.Renode.Peripherals.Timers;
using Antmicro.Renode.Time;

namespace Antmicro.Renode.Peripherals.Wireless
{
    // Renode 1.17.1 has media for 802.15.4 and BLE only, which are empty subclasses as well
    public class LoRaMedium : WirelessMedium
    {
    }

    public static class SX1262Extensions
    {
        // emulation CreateWirelessMedium "name"
        public static void CreateWirelessMedium(this Emulation emulation, string name)
        {
            emulation.ExternalsManager.AddExternal(new LoRaMedium(), name, true);
        }
    }

    // The radio of the RAK11720 behind IO master 1. Frames go through a wireless medium of Renode and carry their PHY
    // parameters; each receiver decides from its own state and time whether it gets them.
    public class SX1262 : Apollo3_SPIDevice, IRadio
    {
        public SX1262(IMachine machine, Apollo3_GPIO gpio, Apollo3_IOM iom, int chipSelect, int dio1Pad = 15,
            int busyPad = 16, int resetPad = 17, int antennaPowerPad = 18) : base(gpio, iom, chipSelect)
        {
            this.machine = machine;
            this.gpio = gpio;
            this.dio1Pad = dio1Pad;
            this.busyPad = busyPad;
            this.resetPad = resetPad;
            antennaPad = antennaPowerPad;
            clock = gpio.Clock;
            timer = clock.CreateTimer(this, "radio", Fire);
            ClockLimitHz = 16000000;
            Seed = ++instances;
            ResetState();
            StartUp(StartMicros, true); // power on
            gpio.Changed += PinsChanged;
            PinsChanged();
        }

        // Frame sent by another node, as if the antenna had heard it
        public void ReceiveFrame(byte[] frame, IRadio sender)
        {
            if(frame.Length == 17 && frame[0] == 2)
            {
                // The sender stopped early. A frame that was dropped or never heard is not found.
                var sent = Get(frame, 1, 8);
                var cut = air.FirstOrDefault(x => x.Sender == sender && x.SentNs == sent);
                if(cut != null)
                {
                    cut.Cut = cut.Start + Ticks(Get(frame, 9, 8) / 1000.0);
                    this.Log(LogLevel.Debug, "Frame of {0} bytes cut after {1:0} us", cut.Payload.Length,
                        Get(frame, 9, 8) / 1000.0);
                }
                return;
            }
            var f = Parse(frame);
            if(f == null)
            {
                this.Log(LogLevel.Warning, "Frame of {0} bytes in an unknown format dropped", frame.Length);
                return;
            }
            // The medium delivers at the next synchronisation of the machines, so the frame may be late
            var lateUs = Math.Max(0, (double)machine.ClockSource.CurrentValue.TotalNanoseconds - f.SentNs) / 1000;
            this.Log(LogLevel.Debug, "Frame of {0} bytes from the medium, {1:0} us late", f.Payload.Length, lateUs);
            if(lateUs > 1000)
            {
                this.Log(LogLevel.Warning, "Frame arrives {0:0} us after it started", lateUs);
            }
            var late = Ticks(lateUs);
            f.Start = clock.Now > late ? clock.Now - late : 0;
            f.Sender = sender;
            Arrive(f);
        }

        // A frame from a remote node that starts now. Explicit header, CRC on, standard IQ, LDRO as the datasheet
        // recommends. The sync word is the 16 bit value of registers 0x0740 and 0x0741, 0x1424 is private.
        public void Inject(uint frequencyHz, int sf, int bandwidthHz, int codingRate, int syncWord, int preamble,
            string payloadHex)
        {
            var bw = Bandwidths.Values.FirstOrDefault(x => Math.Abs(x - bandwidthHz) < x * 0.01);
            if(bw == 0 || sf < 5 || sf > 12 || codingRate < 1 || codingRate > 7 || preamble < 1 || preamble > 0xFFFF
                || syncWord < 0 || syncWord > 0xFFFF)
            {
                throw new RecoverableException("Inject: SF 5 to 12, a LoRa bandwidth, coding rate 1 to 7, preamble 1 to 65535");
            }
            var payload = Unhex(payloadHex);
            if(payload.Length > 255)
            {
                throw new RecoverableException("Inject: at most 255 bytes");
            }
            Arrive(new Frame
            {
                FrequencyHz = frequencyHz, Sf = sf, BandwidthHz = bw, CodingRate = codingRate,
                Ldro = (1 << sf) / bw >= 0.01638, Sync = syncWord, Preamble = preamble, Crc = true, Payload = payload,
                Start = clock.Now
            });
        }

        // One SPI transaction from the monitor, for tests without firmware. Returns MISO in hex.
        public string Transfer(string mosiHex)
        {
            if(Selected)
            {
                throw new RecoverableException("NSS is low, the firmware talks to the radio");
            }
            var mosi = Unhex(mosiHex);
            var miso = new List<byte>();
            fromMonitor = true;
            var next = ChipSelect(true);
            foreach(var value in mosi)
            {
                miso.Add(next);
                next = NextAnswer(value);
            }
            ChipSelect(false);
            fromMonitor = false;
            return Hex(miso);
        }

        // All radios on one medium channel hear each other. The frequency is in the frame.
        public int Channel { get; set; }
        public event Action<IRadio, byte[]> FrameSent;

        // Level of pad 18 at which the antenna switch has power. Disputed, to be measured on hardware.
        public bool AntennaPowerLevel { get; set; } = true;
        // The TCXO of the module starts only with at least this voltage on DIO3, and after this time
        public double TcxoMinVolts { get; set; } = 1.7;
        public uint TcxoStartMicros { get; set; } = 2000;
        // Of every received frame. The packet RSSI that drivers report is the signal after despreading.
        public double RssiDbm { get; set; } = -60;
        public double SnrDb { get; set; } = 8;
        // GetRssiInst without a frame on the air
        public double NoiseDbm { get; set; } = -120;
        // Device errors after power-on, a reset and a cold start: the chip does not yet know that a TCXO clocks it
        public ushort BootErrors { get; set; } = XoscStartErr | ImgCalibErr;
        // BUSY time of commands that do not change the mode. Not in the datasheet.
        public uint BusyMicros { get; set; } = 10;
        // Preamble symbols that a receiver has to hear before it locks
        public int DetectSymbols { get; set; } = 4;
        // A lone NOP while BUSY is high loses nothing, so it is a warning. RadioLib sends one right after a reset.
        public bool NopWhileBusyIsError { get; set; }
        // Random numbers of registers 0x0819 to 0x081C
        public int Seed
        {
            get => seed;
            set
            {
                seed = value;
                rng = new Random(value);
            }
        }
        // Number of the next incoming frames that get lost
        public int DropFrames { get; set; }
        public uint FramesSent { get; private set; }
        // Frames that ended in RxDone with the right payload
        public uint FramesReceived { get; private set; }
        // Payload of the last frame sent, in hex
        public string LastSent { get; private set; } = "";

        public string ChipMode
        {
            get
            {
                switch(state)
                {
                case State.Reset: return "RESET";
                case State.Startup: return "STARTUP";
                case State.Sleep: return dutySleeping ? "SLEEP_DUTY_CYCLE" : "SLEEP";
                case State.StdbyRc: return "STDBY_RC";
                case State.StdbyXosc: return "STDBY_XOSC";
                case State.Fs: return "FS";
                case State.Tx: return "TX";
                default: return rxKind == RxKind.Cad ? "CAD" : rxKind == RxKind.Duty ? "RX_DUTY_CYCLE" : "RX";
                }
            }
        }

        protected override byte ChipSelect(bool selected)
        {
            if(selected)
            {
                return Begin();
            }
            End();
            return 0xFF;
        }

        protected override byte NextAnswer(byte value)
        {
            tx.Add(value);
            if(tx.Count == 1 && !fromMonitor)
            {
                if(Mode != 0)
                {
                    this.Log(LogLevel.Error, "SPI mode {0}, the SX1262 needs mode 0", Mode);
                }
                if(LsbFirst)
                {
                    this.Log(LogLevel.Error, "SPI sends LSB first, the SX1262 needs MSB first");
                }
            }
            return ignore || waking ? (byte)0xFF : Answer(tx.Count);
        }

        // SPI

        private byte Begin()
        {
            tx.Clear();
            readData = null;
            ignore = waking = busyAtStart = false;
            if(resetLow)
            {
                this.Log(LogLevel.Error, "NSS falls while NRESET is low");
                ignore = true;
                return 0xFF;
            }
            if(state == State.Sleep && clock.Now >= sleepSettled)
            {
                waking = true; // MISO is not valid yet, and the chip ignores what comes before STDBY_RC
                Wake();
                return 0xFF;
            }
            if(busy || state == State.Sleep)
            {
                busyAtStart = ignore = true;
                return 0xFF;
            }
            return Status();
        }

        private void End()
        {
            if(waking)
            {
                if(tx.Count != 0 && IsWrite(tx[0]) && !(tx.Count == 1 && tx[0] == 0))
                {
                    this.Log(LogLevel.Error, "{0} sent while the chip wakes up, it is lost", Name(tx[0]));
                }
                return;
            }
            if(busyAtStart)
            {
                if(tx.Count == 0 || (tx.Count == 1 && tx[0] == 0))
                {
                    this.Log(NopWhileBusyIsError ? LogLevel.Error : LogLevel.Warning,
                        "NOP while BUSY is high in {0}, ignored", ChipMode);
                }
                else
                {
                    this.Log(LogLevel.Error, "NSS fell while BUSY was high, {0} is lost", Name(tx[0]));
                }
                return;
            }
            if(!ignore && tx.Count != 0)
            {
                Execute();
                UpdatePins();
            }
        }

        // Answer to the byte at this position: status, then data for the read commands
        private byte Answer(int position)
        {
            var op = tx[0];
            if(op == 0x1D)
            {
                return position >= 4 ? ReadRegister((tx[1] << 8 | tx[2]) + position - 4) : Status();
            }
            if(op == 0x1E)
            {
                return position >= 3 ? buffer[(tx[1] + position - 3) & 0xFF] : Status();
            }
            if(position == 2 && Commands.TryGetValue(op, out var command) && command.Read)
            {
                readData = ReadData(op); // one snapshot per transaction
            }
            return position >= 2 && readData != null && position - 2 < readData.Length ? readData[position - 2] : Status();
        }

        private byte Status()
        {
            int mode;
            switch(state)
            {
            case State.StdbyXosc: mode = 3; break;
            case State.Fs: mode = 4; break;
            case State.Rx: mode = 5; break;
            case State.Tx: mode = 6; break;
            default: mode = 2; break;
            }
            return (byte)(mode << 4 | cmdStatus << 1);
        }

        private byte[] ReadData(byte op)
        {
            switch(op)
            {
            case 0x10: return new[] { (byte)(rxCount >> 8), (byte)rxCount, (byte)(crcCount >> 8), (byte)crcCount,
                (byte)(headerCount >> 8), (byte)headerCount };
            case 0x11: return new[] { packetType };
            case 0x12: return new[] { (byte)(irq >> 8), (byte)irq };
            case 0x13: return new[] { rxLength, rxStart };
            case 0x14: return packetType == LoRa ? new[] { rssiPacket, snrPacket, signalRssiPacket } : new byte[3];
            case 0x15: return new[] { InstantRssi() };
            case 0x17: return new[] { (byte)(errors >> 8), (byte)errors };
            default: return new byte[0];
            }
        }

        private void Execute()
        {
            var op = tx[0];
            var n = tx.Count - 1;
            cmdStatus = 0;
            if(op == 0 && n == 0)
            {
                return; // NOP
            }
            if(!Commands.TryGetValue(op, out var command))
            {
                Bad("Unknown opcode 0x{0:X2}", op);
                return;
            }
            int min = command.Min, max = command.Max;
            if(op == 0x8B || op == 0x8C)
            {
                // LoRa uses 4 of the 8 modulation and 6 of the 9 packet parameters
                max = op == 0x8B ? 8 : 9;
                min = packetType == LoRa ? (op == 0x8B ? 4 : 6) : max;
            }
            if(n < min || n > max)
            {
                Bad("{0} with {1} parameter bytes, it takes {2}", command.Name, n,
                    max == int.MaxValue ? "at least " + min : min == max ? min.ToString() : min + " to " + max);
                return;
            }
            this.Log(LogLevel.Debug, "{0} {1} in {2}", command.Name, Hex(tx.Skip(1).Take(16)), ChipMode);
            if(command.Read)
            {
                return; // BUSY stays low
            }
            var refused = Refused(op);
            if(refused != null)
            {
                this.Log(LogLevel.Error, "{0} {1}", command.Name, refused);
                cmdStatus = 5;
                return;
            }
            BusyFor(BusyMicros);
            var from = state;
            switch(op)
            {
            case 0x00: // ResetStats
                rxCount = crcCount = headerCount = 0;
                break;
            case 0x02: // ClearIrqStatus
                irq &= (ushort)~U16(0);
                break;
            case 0x07: // ClearDeviceErrors
                errors = 0;
                break;
            case 0x08: // SetDioIrqParams
                irqMask = (ushort)U16(0);
                dio1Mask = (ushort)U16(2);
                break;
            case 0x0D: // WriteRegister
                for(var i = 2; i < n; i++)
                {
                    WriteRegister(U16(0) + i - 2, P(i));
                }
                break;
            case 0x0E: // WriteBuffer
                for(var i = 1; i < n; i++)
                {
                    buffer[(P(0) + i - 1) & 0xFF] = P(i);
                }
                break;
            case 0x80: // SetStandby
                if(P(0) > 1)
                {
                    Bad("SetStandby 0x{0:X2}", P(0));
                }
                else if(P(0) == 0)
                {
                    Switch(State.StdbyRc, SwitchMicros(from, State.StdbyRc), null);
                }
                else
                {
                    if(!tcxoMode)
                    {
                        regs[0x0911] = 0x12; // XTA trim of the crystal
                    }
                    Switch(State.StdbyXosc, SwitchMicros(from, State.StdbyXosc) + Oscillator(from), null);
                }
                break;
            case 0x82: // SetRx
                Switch(State.Rx, SwitchMicros(from, State.Rx) + Oscillator(from), StartListening);
                var rxTimeout = U24(0);
                rxKind = rxTimeout == 0 ? RxKind.Single : rxTimeout == 0xFFFFFF ? RxKind.Continuous : RxKind.Timed;
                if(rxKind != RxKind.Continuous)
                {
                    rxPointer = rxBase; // continuous goes on from the last packet
                }
                if(rxKind == RxKind.Timed)
                {
                    var s = session;
                    StartRtc(rxTimeout * RtcMicros, () => RxTimeout(s));
                }
                break;
            case 0x83: // SetTx
            case 0xD1: // SetTxContinuousWave
            case 0xD2: // SetTxInfinitePreamble
                Switch(State.Tx, SwitchMicros(from, State.Tx) + Oscillator(from), StartTx);
                txPacket = op == 0x83;
                if(op == 0x83 && U24(0) != 0)
                {
                    var e = modeEpoch;
                    StartRtc(U24(0) * RtcMicros, () => TxTimeout(e));
                }
                break;
            case 0x84: // SetSleep
                if((P(0) & ~4) != 0)
                {
                    Bad("SetSleep 0x{0:X2} sets reserved bits, rev 2.2 has no RTC wake-up", P(0));
                    break;
                }
                Enter(State.Sleep);
                StopRtc();
                warmSleep = (P(0) & 4) != 0;
                sleepSettled = clock.Now + Ticks(SleepEnterMicros);
                Array.Clear(buffer, 0, buffer.Length);
                break;
            case 0x86: // SetRfFrequency
                var hz = U32(0) * 32e6 / (1 << 25);
                if(hz < 150e6 || hz > 960e6)
                {
                    Bad("SetRfFrequency {0:0} Hz, the range is 150 to 960 MHz", hz);
                    break;
                }
                frequencyHz = hz;
                break;
            case 0x88: // SetCadParams
                if(P(0) > 4 || P(3) > 1)
                {
                    Bad("SetCadParams with {0} symbols and exit mode {1}", P(0), P(3));
                    break;
                }
                cadSymbols = 1 << P(0);
                cadExitRx = P(3) == 1;
                cadTimeout = U24(4);
                break;
            case 0x89: // Calibrate
                if((P(0) & 0x80) != 0)
                {
                    Bad("Calibrate 0x{0:X2} sets bit 7", P(0));
                    break;
                }
                var delay = Oscillator(from);
                if(!ClockOk)
                {
                    var mask = P(0);
                    var failed = (ushort)((mask & 7) | ((mask & 0x38) != 0 ? 8 : 0) | ((mask & 0x40) != 0 ? ImgCalibErr : 0));
                    After(delay + CalibrateMicros, () => errors |= failed);
                }
                BusyFor(delay + CalibrateMicros);
                break;
            case 0x8A: // SetPacketType
                if(P(0) != 0 && P(0) != LoRa && P(0) != 3)
                {
                    Bad("SetPacketType 0x{0:X2}", P(0));
                    break;
                }
                packetType = P(0);
                typeSet = true;
                modulationSet = packetSet = false; // the parameters of the old type are lost
                break;
            case 0x8B: // SetModulationParams
                if(!typeSet)
                {
                    this.Log(LogLevel.Warning, "SetModulationParams before SetPacketType");
                }
                if(packetType == LoRa)
                {
                    if(P(0) < 5 || P(0) > 12 || !Bandwidths.ContainsKey(P(1)) || P(2) < 1 || P(2) > 7 || P(3) > 1)
                    {
                        Bad("SetModulationParams SF {0}, bandwidth 0x{1:X2}, coding rate {2}, LDRO {3}", P(0), P(1), P(2), P(3));
                        break;
                    }
                    sf = P(0);
                    bandwidthHz = Bandwidths[P(1)];
                    codingRate = P(2);
                    ldro = P(3) == 1;
                }
                modulationSet = true;
                break;
            case 0x8C: // SetPacketParams
                if(!typeSet || !modulationSet)
                {
                    this.Log(LogLevel.Warning, "SetPacketParams before SetPacketType and SetModulationParams");
                }
                if(packetType == LoRa)
                {
                    if(U16(0) == 0 || P(2) > 1 || P(4) > 1 || P(5) > 1)
                    {
                        Bad("SetPacketParams preamble {0}, header {1}, CRC {2}, IQ {3}", U16(0), P(2), P(4), P(5));
                        break;
                    }
                    preamble = U16(0);
                    implicitHeader = P(2) == 1;
                    payloadLength = P(3);
                    crc = P(4) == 1;
                    invertIq = P(5) == 1;
                }
                packetSet = true;
                break;
            case 0x8E: // SetTxParams
                var power = (sbyte)P(0);
                if(power < (deviceSel == 0 ? -9 : -17) || power > (deviceSel == 0 ? 22 : 14) || P(1) > 7)
                {
                    Bad("SetTxParams {0} dBm, ramp {1}, for the {2} PA", power, P(1), deviceSel == 0 ? "high power" : "low power");
                    break;
                }
                ramp = P(1);
                break;
            case 0x8F: // SetBufferBaseAddress
                txBase = P(0);
                rxBase = rxPointer = P(1); // UNVERIFIED that the pointer follows the base at once
                break;
            case 0x93: // SetRxTxFallbackMode
                if(P(0) != 0x20 && P(0) != 0x30 && P(0) != 0x40)
                {
                    Bad("SetRxTxFallbackMode 0x{0:X2}", P(0));
                    break;
                }
                fallback = P(0);
                break;
            case 0x94: // SetRxDutyCycle
                if(U24(0) == 0)
                {
                    break; // only stores the setup
                }
                Switch(State.Rx, SwitchMicros(from, State.Rx) + Oscillator(from), DutyWindow);
                rxKind = RxKind.Duty;
                rxPointer = rxBase;
                dutyRxMicros = U24(0) * RtcMicros;
                dutySleepMicros = U24(3) * RtcMicros;
                break;
            case 0x95: // SetPaConfig
                if(P(2) > 1 || P(3) != 1 || P(1) > 7 || P(0) > (P(2) == 0 || frequencyHz < 400e6 ? 4 : 7))
                {
                    Bad("SetPaConfig duty cycle {0}, hpMax {1}, device {2}, paLut {3}", P(0), P(1), P(2), P(3));
                    break;
                }
                deviceSel = P(2);
                regs[0x08E7] = (byte)(deviceSel == 0 ? 0x38 : 0x18); // OCP of the selected PA
                break;
            case 0x96: // SetRegulatorMode
            case 0x9D: // SetDIO2AsRfSwitchCtrl
            case 0x9F: // StopTimerOnPreamble
                if(P(0) > 1)
                {
                    Bad("{0} 0x{1:X2}", command.Name, P(0));
                    break;
                }
                dio2Switch = op == 0x9D ? P(0) == 1 : dio2Switch;
                stopOnPreamble = op == 0x9F ? P(0) == 1 : stopOnPreamble;
                break;
            case 0x97: // SetDIO3AsTcxoCtrl
                if(P(0) > 7)
                {
                    Bad("SetDIO3AsTcxoCtrl voltage code {0}", P(0));
                    break;
                }
                tcxoMode = true;
                tcxoVolts = TcxoVolts[P(0)];
                tcxoDelayMicros = U24(1) * RtcMicros;
                regs[0x0911] = 0x2F;
                break;
            case 0x98: // CalibrateImage
                var imageDelay = Oscillator(from);
                if(!ClockOk)
                {
                    After(imageDelay + ImageMicros, () => errors |= ImgCalibErr);
                }
                BusyFor(imageDelay + ImageMicros);
                break;
            case 0xA0: // SetLoRaSymbNumTimeout
                if(P(0) <= 64 ? P(0) % 2 != 0 : P(0) % 8 != 0)
                {
                    Bad("SetLoRaSymbNumTimeout {0}: even up to 64, then steps of 8", P(0));
                    break;
                }
                symbNum = P(0);
                break;
            case 0xC1: // SetFs
                Switch(State.Fs, SwitchMicros(from, State.Fs) + Oscillator(from), null);
                break;
            case 0xC5: // SetCad
                Switch(State.Rx, SwitchMicros(from, State.Rx) + Oscillator(from), StartCad);
                rxKind = RxKind.Cad;
                rxPointer = rxBase;
                break;
            }
        }

        // Why the command may not run now, or null
        private string Refused(byte op)
        {
            switch(op)
            {
            case 0x89:
            case 0x8A:
            case 0x96:
                return state == State.StdbyRc ? null : "is only allowed in STDBY_RC, not in " + ChipMode;
            case 0x84:
                return state == State.StdbyRc || state == State.StdbyXosc ? null : "is only allowed in standby, not in " + ChipMode;
            case 0x94:
                if(state == State.StdbyXosc)
                {
                    this.Log(LogLevel.Warning, "SetRxDutyCycle in STDBY_XOSC, the datasheet describes it from STDBY_RC");
                }
                else if(state != State.StdbyRc)
                {
                    return "is only allowed in standby, not in " + ChipMode;
                }
                break;
            case 0xC5:
                if(packetType != LoRa)
                {
                    return "needs packet type LoRa";
                }
                break;
            }
            var lora = packetType == LoRa;
            if((op == 0x82 || op == 0x83 || op == 0x94 || op == 0xC5) && lora && !modulationSet)
            {
                return "before SetModulationParams";
            }
            if((op == 0x82 || op == 0x83 || op == 0x94) && lora && !packetSet)
            {
                return "before SetPacketParams";
            }
            return null;
        }

        private void Bad(string format, params object[] args)
        {
            this.Log(LogLevel.Error, format, args);
            cmdStatus = 4;
        }

        private byte ReadRegister(int address)
        {
            address &= 0xFFFF;
            if(address >= 0x0819 && address <= 0x081C && listening)
            {
                regs[address] = (byte)rng.Next(256); // fresh only in RX, UNVERIFIED
            }
            return regs[address];
        }

        private void WriteRegister(int address, byte value)
        {
            address &= 0xFFFF;
            if((address == 0x0911 || address == 0x0912) && state != State.StdbyXosc)
            {
                this.Log(LogLevel.Error, "Trim register 0x{0:X4} written in {1}, only allowed in STDBY_XOSC", address, ChipMode);
            }
            if(address >= 0x0819 && address <= 0x081C)
            {
                return;
            }
            if(address == 0x0902 && value == 0)
            {
                StopRtc(); // workaround of errata 15.3
            }
            regs[address] = value;
        }

        // Modes

        private void Enter(State next)
        {
            // The PA stops. Receivers learn how much of the frame went out, nothing if it ended normally.
            var now = clock.Now;
            if(sending != null && now < sending.End)
            {
                var cut = new List<byte> { 2 };
                Put(cut, sending.SentNs, 8);
                Put(cut, (ulong)Math.Round((now > sending.Start ? now - sending.Start : 0) * 1000.0
                    / Apollo3_Clock.TicksPerMicro), 8);
                FrameSent?.Invoke(this, cut.ToArray());
            }
            sending = null;
            StopListening();
            dutySleeping = false;
            rxKind = RxKind.None;
            if(!rtcStale)
            {
                StopRtc();
            }
            modeEpoch++;
            state = next;
        }

        // BUSY stays high until the new mode is ready
        private void Switch(State next, double micros, Action ready)
        {
            Enter(next);
            busy = true;
            busyToken++;
            var e = modeEpoch;
            After(micros, () =>
            {
                if(e == modeEpoch)
                {
                    busy = false;
                    ready?.Invoke();
                    UpdatePins();
                }
            });
        }

        private void BusyFor(double micros)
        {
            busy = true;
            var token = ++busyToken;
            After(micros, () =>
            {
                if(token == busyToken)
                {
                    busy = false;
                    UpdatePins();
                }
            });
        }

        // Times of table 8-2. TX entries include a PA ramp of 40 us there, UNVERIFIED.
        private double SwitchMicros(State from, State to)
        {
            double us;
            switch(to)
            {
            case State.StdbyRc:
                us = from == State.StdbyRc ? 0 : LeaveMicros;
                break;
            case State.StdbyXosc:
                us = from == State.StdbyRc ? 31 : from == State.StdbyXosc ? 0 : LeaveMicros;
                break;
            case State.Fs:
                us = from == State.StdbyRc ? 50 : from == State.StdbyXosc ? 40 : from == State.Fs ? 0 : 15;
                break;
            case State.Rx:
                us = from == State.StdbyRc ? 83 : from == State.StdbyXosc ? 62 : from == State.Tx ? 92 : 41;
                break;
            default:
                us = (from == State.StdbyRc ? 126 : from == State.StdbyXosc ? 105 : from == State.Rx ? 92 : 76) - 40
                    + RampMicros[ramp];
                break;
            }
            return Math.Max(us, BusyMicros);
        }

        // Extra time to start the 32 MHz clock, and the error if it does not start
        private double Oscillator(State from)
        {
            if(from == State.StdbyXosc || from == State.Fs || from == State.Tx || from == State.Rx)
            {
                return 0;
            }
            var delay = tcxoMode ? tcxoDelayMicros : 0;
            if(!ClockOk)
            {
                After(delay, () => errors |= XoscStartErr);
            }
            return delay;
        }

        private State Fallback => fallback == 0x40 ? State.Fs : fallback == 0x30 ? State.StdbyXosc : State.StdbyRc;

        private void StartUp(double micros, bool cold)
        {
            Enter(State.Startup);
            busy = true;
            busyToken++;
            var e = modeEpoch;
            After(micros, () =>
            {
                if(e == modeEpoch)
                {
                    errors |= cold ? BootErrors : (ushort)0;
                    state = State.StdbyRc;
                    busy = false;
                    UpdatePins();
                }
            });
            UpdatePins();
        }

        private void Wake()
        {
            if(dutySleeping)
            {
                StartUp(WarmMicros, false);
            }
            else if(warmSleep)
            {
                irq = 0; // UNVERIFIED
                var count = Math.Min((int)regs[0x029F], 4);
                if(!Enumerable.Range(0, count).Any(i => (regs[0x02A0 + 2 * i] << 8 | regs[0x02A1 + 2 * i]) == 0x08AC))
                {
                    regs[0x08AC] = 0x94; // the RX gain is not retained unless listed
                }
                regs[0x0580] = regs[0x0583] = regs[0x0584] = regs[0x0585] = 0;
                regs[0x0920] = 0x01; // manual DIO3 setup is overwritten
                StartUp(WarmMicros, false);
            }
            else
            {
                ResetState();
                StartUp(StartMicros, true);
            }
        }

        private void PinsChanged()
        {
            var low = gpio.Driver(resetPad) == Line.Low;
            if(low == resetLow)
            {
                return;
            }
            resetLow = low;
            if(low)
            {
                resetSince = clock.Now;
                ResetState();
                Enter(State.Reset);
                busy = true;
                busyToken++;
                UpdatePins();
                return;
            }
            var us = (clock.Now - resetSince) / (double)Apollo3_Clock.TicksPerMicro;
            if(us < 100)
            {
                this.Log(LogLevel.Error, "NRESET low for {0:0} us, the datasheet asks for 100 us", us);
            }
            StartUp(StartMicros, true);
        }

        // TX

        private void StartTx()
        {
            if(!txPacket)
            {
                return; // carrier or endless preamble until the next mode command, not on the medium
            }
            var e = modeEpoch;
            if(packetType != LoRa)
            {
                this.Log(LogLevel.Warning, "Only LoRa is modelled, TX ends without a frame");
                After(1000, () => TxDone(e));
                return;
            }
            var payload = Enumerable.Range(0, payloadLength).Select(i => buffer[(txBase + i) & 0xFF]).ToArray();
            var f = new Frame
            {
                FrequencyHz = frequencyHz, Sf = sf, BandwidthHz = bandwidthHz, CodingRate = codingRate, Ldro = ldro,
                Sync = regs[0x0740] << 8 | regs[0x0741], Preamble = preamble, Implicit = implicitHeader, Crc = crc,
                InvertIq = invertIq, Payload = payload, Start = clock.Now
            };
            var problem = PathProblem();
            if(problem == null)
            {
                FramesSent++;
                LastSent = Hex(payload);
                f.SentNs = machine.ClockSource.CurrentValue.TotalNanoseconds;
                sending = f;
                FrameSent?.Invoke(this, Serialize(f, f.SentNs));
            }
            else
            {
                this.Log(LogLevel.Warning, "TX does not radiate: {0}", problem);
            }
            At(f.End, () => TxDone(e));
        }

        private void TxDone(ulong e)
        {
            if(e != modeEpoch)
            {
                return;
            }
            StopRtc();
            cmdStatus = 6;
            Raise(TxDoneIrq);
            Enter(Fallback);
            UpdatePins();
        }

        private void TxTimeout(ulong e)
        {
            Raise(TimeoutIrq);
            if(e == modeEpoch && state == State.Tx)
            {
                Enter(State.StdbyRc);
                UpdatePins();
            }
        }

        // RX

        private void StartListening()
        {
            listening = true;
            locked = false;
            current = null;
            searchSince = clock.Now;
            if(symbNum != 0 && rxKind != RxKind.Duty)
            {
                var s = session;
                At(searchSince + Ticks(symbNum * SymbolMicros), () =>
                {
                    if(s == session && listening && !locked)
                    {
                        Raise(TimeoutIrq);
                        if(rxKind != RxKind.Continuous)
                        {
                            Enter(State.StdbyRc);
                            UpdatePins();
                        }
                    }
                });
            }
            TryLock();
        }

        private void StopListening()
        {
            session++;
            listening = false;
            current = null;
        }

        private void RxTimeout(ulong s)
        {
            Raise(TimeoutIrq);
            if(s == session && state == State.Rx)
            {
                Enter(State.StdbyRc);
                UpdatePins();
            }
        }

        private void StartCad()
        {
            cadStart = clock.Now;
            var s = session;
            After((cadSymbols + 0.5) * SymbolMicros, () => CadDone(s));
        }

        private void CadDone(ulong s)
        {
            if(s != session)
            {
                return;
            }
            var end = cadStart + Ticks(cadSymbols * SymbolMicros);
            // Collided frames are still activity
            var detected = PathProblem() == null && air.Any(f => f.Start < end && f.Until > cadStart && SamePhy(f));
            Raise((ushort)(CadDoneIrq | (detected ? CadDetectedIrq : 0)));
            if(detected && cadExitRx)
            {
                rxKind = RxKind.CadRx;
                listening = true;
                locked = false;
                searchSince = cadStart; // the symbols of the scan count for the preamble
                if(cadTimeout != 0)
                {
                    StartRtc(cadTimeout * RtcMicros, () => RxTimeout(s));
                }
                TryLock();
            }
            else
            {
                Enter(State.StdbyRc);
                UpdatePins();
            }
        }

        private void DutyWindow()
        {
            StartListening();
            var s = session;
            StartRtc(dutyRxMicros, () => DutyWindowEnd(s));
        }

        // No preamble in the window, or no header in time: sleep, then listen again
        private void DutyWindowEnd(ulong s)
        {
            if(s != session || rxKind != RxKind.Duty)
            {
                return;
            }
            if(current != null)
            {
                this.Log(LogLevel.Warning, "RX duty cycle: no header within 2 * rxPeriod + sleepPeriod after the preamble, "
                    + "the datasheet asks the sender for Tpreamble + Theader <= 2 * rxPeriod + sleepPeriod");
            }
            StopListening();
            busy = true;
            busyToken++;
            var e = modeEpoch;
            After(DutyOverheadMicros, () =>
            {
                if(e != modeEpoch)
                {
                    return;
                }
                state = State.Sleep;
                dutySleeping = true;
                sleepSettled = clock.Now;
                StartRtc(dutySleepMicros, () =>
                {
                    if(e != modeEpoch || !dutySleeping)
                    {
                        return;
                    }
                    dutySleeping = false;
                    state = State.Rx;
                    UpdatePins();
                    After(DutyOverheadMicros + Oscillator(State.Sleep), () =>
                    {
                        if(e == modeEpoch)
                        {
                            busy = false;
                            DutyWindow();
                            UpdatePins();
                        }
                    });
                });
                UpdatePins();
            });
            UpdatePins();
        }

        private void Arrive(Frame f)
        {
            if(DropFrames > 0)
            {
                DropFrames--;
                this.Log(LogLevel.Info, "Frame dropped on purpose, {0} more to drop", DropFrames);
                return;
            }
            var now = clock.Now;
            air.RemoveAll(x => x.End + Ticks(1000000) < now);
            foreach(var other in air.Where(x => x.Start < f.Until && f.Start < x.Until
                && Math.Abs(x.FrequencyHz - f.FrequencyHz) < (x.BandwidthHz + f.BandwidthHz) / 2))
            {
                other.Collided = f.Collided = true;
            }
            if(f.Collided)
            {
                this.Log(LogLevel.Info, "Frames collide on {0:0} Hz", f.FrequencyHz);
            }
            air.Add(f);
            TryLock();
        }

        // Each frame gets one chance per RX session to be locked on
        private void TryLock()
        {
            if(!listening || current != null)
            {
                return;
            }
            foreach(var f in air.Where(x => x.LockSession != session))
            {
                var lockAt = Math.Max(f.Start, searchSince) + (ulong)(DetectSymbols * f.SymbolTicks);
                if(lockAt <= f.At(f.Preamble))
                {
                    f.LockSession = session;
                    var s = session;
                    At(lockAt, () => Lock(f, s, lockAt));
                }
            }
        }

        private void Release()
        {
            current = null;
            searchSince = clock.Now;
            if(rxKind == RxKind.Duty && !rtcRunning)
            {
                DutyWindowEnd(session); // the header stopped the window timer, so the loop goes on from here
                return;
            }
            TryLock();
        }

        private void Lock(Frame f, ulong s, ulong at)
        {
            if(s != session || !listening || current != null || f.Collided || f.Cut <= at || !CanHear(f))
            {
                return;
            }
            current = f;
            locked = true;
            Raise(PreambleIrq);
            if(rxKind == RxKind.Duty)
            {
                StartRtc(2 * dutyRxMicros + dutySleepMicros, () => DutyWindowEnd(s));
            }
            else if(stopOnPreamble && rtcRunning)
            {
                StopRtc();
            }
            At(f.HeaderEnd, () => Header(f, s));
        }

        private void Header(Frame f, ulong s)
        {
            if(s != session || current != f)
            {
                return;
            }
            if(!listening || !CanHear(f) || f.Sync != (regs[0x0740] << 8 | regs[0x0741]))
            {
                Release(); // a preamble without a packet for us
                return;
            }
            if(!implicitHeader)
            {
                if(f.Implicit || f.Collided || f.Cut < f.HeaderEnd)
                {
                    headerCount = (ushort)Math.Min(headerCount + 1, 0xFFFF);
                    Raise(HeaderErrIrq);
                    Release();
                    return;
                }
                Raise(HeaderValidIrq);
                if(rtcRunning)
                {
                    StopRtc(); // the RX timer stops on the header
                }
            }
            At(f.End, () => EndOfFrame(f, s));
        }

        private void EndOfFrame(Frame f, ulong s)
        {
            if(s != session || current != f)
            {
                return;
            }
            if(!listening || !CanHear(f))
            {
                Release();
                return;
            }
            current = null;
            int length;
            // A collision or a cut after the header ends in a CRC error
            bool crcOn, good = f.Ldro == ldro && !f.Collided && f.Cut >= f.End;
            if(!implicitHeader)
            {
                length = f.Payload.Length;
                crcOn = f.Crc;
                regs[0x0749] = (byte)((regs[0x0749] & 0x8F) | (f.CodingRate & 7) << 4);
                regs[0x076B] = (byte)((regs[0x076B] & 0xEF) | (f.Crc ? 0x10 : 0));
            }
            else
            {
                length = payloadLength;
                crcOn = crc;
                good &= f.Implicit && f.Payload.Length == length && f.CodingRate == codingRate && f.Crc == crc;
            }
            for(var i = 0; i < length; i++)
            {
                buffer[(rxPointer + i) & 0xFF] = good && i < f.Payload.Length ? f.Payload[i] : (byte)rng.Next(256);
            }
            rxStart = rxPointer;
            rxLength = (byte)length;
            rxPointer = (byte)(rxPointer + length);
            signalRssiPacket = Rssi(RssiDbm);
            rssiPacket = Rssi(SnrDb < 0 ? RssiDbm - SnrDb : RssiDbm); // noise dominates below 0 dB, UNVERIFIED
            snrPacket = (byte)(sbyte)Math.Max(-128, Math.Min(127, Math.Round(SnrDb * 4)));
            rxCount = (ushort)Math.Min(rxCount + 1, 0xFFFF);
            var crcError = crcOn && !good;
            if(crcError)
            {
                crcCount = (ushort)Math.Min(crcCount + 1, 0xFFFF);
            }
            else
            {
                cmdStatus = 2;
            }
            FramesReceived += good ? 1u : 0;
            Raise((ushort)(RxDoneIrq | (crcError ? CrcErrIrq : 0)));
            if(rxKind == RxKind.Continuous)
            {
                Release();
                return;
            }
            if(rxKind != RxKind.Duty && implicitHeader && rtcRunning)
            {
                rtcStale = true; // errata 15.3: the timer goes on and fires later
            }
            Enter(rxKind == RxKind.Duty ? State.StdbyRc : Fallback);
            UpdatePins();
        }

        private bool SamePhy(Frame f)
        {
            if(packetType != LoRa || !modulationSet || f.Sf != sf || Math.Abs(f.BandwidthHz - bandwidthHz) > 1
                || f.InvertIq != invertIq)
            {
                return false;
            }
            // Table 3-8: 25 % of the bandwidth, and less at SF10 to SF12
            var limit = Math.Min(bandwidthHz / 4, sf == 12 ? 50e-6 * frequencyHz : sf == 11 ? 100e-6 * frequencyHz
                : sf == 10 ? 200e-6 * frequencyHz : double.MaxValue);
            return Math.Abs(f.FrequencyHz - frequencyHz) <= limit;
        }

        private bool CanHear(Frame f) => packetSet && SamePhy(f) && PathProblem() == null;

        private string PathProblem()
        {
            var problems = new List<string>();
            if(!dio2Switch)
            {
                problems.Add("DIO2 does not drive the RF switch");
            }
            if(gpio.Driver(antennaPad) != (AntennaPowerLevel ? Line.High : Line.Low))
            {
                problems.Add(string.Format("pad {0} is not driven {1}", antennaPad, AntennaPowerLevel ? "high" : "low"));
            }
            if(!ClockOk)
            {
                problems.Add("the TCXO does not run");
            }
            return problems.Count == 0 ? null : string.Join(", ", problems);
        }

        private bool ClockOk => tcxoMode && tcxoVolts >= TcxoMinVolts - 0.001 && tcxoDelayMicros >= TcxoStartMicros;

        private byte InstantRssi()
        {
            var now = clock.Now;
            var busyChannel = listening && PathProblem() == null && air.Any(f => f.Start <= now && now < f.Until
                && Math.Abs(f.FrequencyHz - frequencyHz) < (f.BandwidthHz + bandwidthHz) / 2);
            return Rssi(busyChannel ? RssiDbm : NoiseDbm);
        }

        private static byte Rssi(double dbm) => (byte)Math.Max(0, Math.Min(255, Math.Round(-2 * dbm)));

        private double SymbolMicros => (1 << sf) / bandwidthHz * 1e6;

        // IRQs, pins, timers

        private void Raise(ushort bits)
        {
            irq |= (ushort)(bits & irqMask);
            UpdatePins();
        }

        // Driven in STDBY_RC and above. BUSY has a pull-up and DIO1 a pull-down in reset, start-up and sleep.
        private void UpdatePins()
        {
            var awake = state != State.Reset && state != State.Startup && state != State.Sleep;
            var busyLine = awake ? (busy ? Line.High : Line.Low) : Line.None;
            var dio1Line = awake ? ((irq & irqMask & dio1Mask) != 0 ? Line.High : Line.Low) : Line.None;
            if(!awake && !busyPulledUp)
            {
                busyPulledUp = true;
                gpio.PullUpOutside(busyPad, true); // before the driver lets go, so that BUSY does not glitch
            }
            if(busyLine != busyDriven)
            {
                busyDriven = busyLine;
                gpio.DriveOutside(busyPad, busyLine);
            }
            if(awake && busyPulledUp)
            {
                busyPulledUp = false;
                gpio.PullUpOutside(busyPad, false);
            }
            if(dio1Line != dio1Driven)
            {
                dio1Driven = dio1Line;
                gpio.DriveOutside(dio1Pad, dio1Line);
            }
        }

        // The real time counter: RX and TX timeouts, duty cycle windows
        private void StartRtc(double micros, Action action)
        {
            var token = ++rtcEpoch;
            rtcRunning = true;
            rtcStale = false;
            After(micros, () =>
            {
                if(token == rtcEpoch)
                {
                    rtcRunning = rtcStale = false;
                    action();
                }
            });
        }

        private void StopRtc()
        {
            rtcEpoch++;
            rtcRunning = rtcStale = false;
        }

        private void After(double micros, Action action) => At(clock.Now + Ticks(micros), action);

        // ponytail: linear list of events, enough for a few at a time
        private void At(ulong time, Action action)
        {
            events.Add(new KeyValuePair<ulong, Action>(time, action));
            if(!firing)
            {
                Arm();
            }
        }

        private void Arm()
        {
            if(events.Count == 0)
            {
                timer.Enabled = false;
                return;
            }
            var next = events.Min(x => x.Key);
            var now = clock.Now;
            clock.Start(timer, next > now ? next - now : 0);
        }

        private void Fire()
        {
            firing = true;
            while(true)
            {
                var now = clock.Now;
                var index = -1;
                for(var i = 0; i < events.Count; i++)
                {
                    if(events[i].Key <= now && (index < 0 || events[i].Key < events[index].Key))
                    {
                        index = i;
                    }
                }
                if(index < 0)
                {
                    break;
                }
                var action = events[index].Value;
                events.RemoveAt(index);
                action();
            }
            firing = false;
            Arm();
        }

        private void ResetState()
        {
            Array.Clear(regs, 0, regs.Length);
            foreach(var r in ResetValues)
            {
                regs[r.Key] = r.Value;
            }
            // Not in the datasheet: real chips hold this string, and RadioLib compares its first 6 bytes
            var version = Encoding.ASCII.GetBytes("SX1261 V2D 2D02");
            Array.Copy(version, 0, regs, 0x0320, version.Length);
            for(var a = 0x0819; a <= 0x081C; a++)
            {
                regs[a] = (byte)rng.Next(256);
            }
            Array.Clear(buffer, 0, buffer.Length);
            irq = irqMask = dio1Mask = errors = rxCount = crcCount = headerCount = 0;
            packetType = 0;
            typeSet = modulationSet = packetSet = false;
            sf = 7;
            bandwidthHz = 125000;
            codingRate = 1;
            preamble = 12;
            ldro = implicitHeader = crc = invertIq = false;
            payloadLength = 0;
            frequencyHz = 0;
            tcxoMode = dio2Switch = stopOnPreamble = cadExitRx = false;
            tcxoVolts = tcxoDelayMicros = 0;
            fallback = 0x20;
            deviceSel = 1; // low power PA after reset
            ramp = 2;
            txBase = rxBase = rxPointer = rxStart = rxLength = 0;
            symbNum = 0;
            cadSymbols = 1;
            cadTimeout = 0;
            rssiPacket = snrPacket = signalRssiPacket = 0;
            cmdStatus = 0;
            StopRtc();
        }

        // Frames on the medium: version 1, frequency in Hz (4 bytes), SF, bandwidth in Hz (4), coding rate,
        // flags (bit 0 LDRO, 1 implicit header, 2 CRC, 3 inverted IQ), sync word (2), preamble symbols (2),
        // virtual time of the start in ns (8), payload length, payload. Big endian. A TX that stops early sends
        // version 2: virtual time of the start in ns (8) and time on air in ns (8).
        private static byte[] Serialize(Frame f, ulong sentNs)
        {
            var b = new List<byte> { 1 };
            Put(b, (ulong)Math.Round(f.FrequencyHz), 4);
            b.Add((byte)f.Sf);
            Put(b, (ulong)Math.Round(f.BandwidthHz), 4);
            b.Add((byte)f.CodingRate);
            b.Add((byte)((f.Ldro ? 1 : 0) | (f.Implicit ? 2 : 0) | (f.Crc ? 4 : 0) | (f.InvertIq ? 8 : 0)));
            Put(b, (ulong)f.Sync, 2);
            Put(b, (ulong)f.Preamble, 2);
            Put(b, sentNs, 8);
            b.Add((byte)f.Payload.Length);
            b.AddRange(f.Payload);
            return b.ToArray();
        }

        private static Frame Parse(byte[] b)
        {
            if(b.Length < 25 || b[0] != 1 || b.Length != 25 + b[24])
            {
                return null;
            }
            var bw = Bandwidths.Values.FirstOrDefault(x => Math.Abs(x - Get(b, 6, 4)) < x * 0.01);
            if(bw == 0 || b[5] < 5 || b[5] > 12)
            {
                return null;
            }
            return new Frame
            {
                FrequencyHz = Get(b, 1, 4), Sf = b[5], BandwidthHz = bw, CodingRate = b[10], Ldro = (b[11] & 1) != 0,
                Implicit = (b[11] & 2) != 0, Crc = (b[11] & 4) != 0, InvertIq = (b[11] & 8) != 0, Sync = (int)Get(b, 12, 2),
                Preamble = (int)Get(b, 14, 2), SentNs = Get(b, 16, 8), Payload = b.Skip(25).ToArray()
            };
        }

        private static void Put(List<byte> b, ulong value, int count)
        {
            for(var i = count - 1; i >= 0; i--)
            {
                b.Add((byte)(value >> (8 * i)));
            }
        }

        private static ulong Get(byte[] b, int offset, int count)
        {
            ulong value = 0;
            for(var i = 0; i < count; i++)
            {
                value = value << 8 | b[offset + i];
            }
            return value;
        }

        private static byte[] Unhex(string hex)
        {
            hex = (hex ?? "").Replace(" ", "");
            if(hex.Length % 2 != 0 || hex.Any(c => !Uri.IsHexDigit(c)))
            {
                throw new RecoverableException("Not hex: " + hex);
            }
            return Enumerable.Range(0, hex.Length / 2).Select(i => Convert.ToByte(hex.Substring(2 * i, 2), 16)).ToArray();
        }

        private static string Hex(IEnumerable<byte> bytes) => string.Concat(bytes.Select(x => x.ToString("X2")));

        private static ulong Ticks(double micros) => (ulong)Math.Round(Math.Max(0, micros) * Apollo3_Clock.TicksPerMicro);

        private static bool IsWrite(byte op) => !Commands.TryGetValue(op, out var c) || !c.Read;

        private static string Name(byte op) => Commands.TryGetValue(op, out var c) ? c.Name : string.Format("opcode 0x{0:X2}", op);

        private byte P(int i) => tx[1 + i];
        private int U16(int i) => P(i) << 8 | P(i + 1);
        private int U24(int i) => P(i) << 16 | P(i + 1) << 8 | P(i + 2);
        private uint U32(int i) => (uint)(P(i) << 24 | P(i + 1) << 16 | P(i + 2) << 8 | P(i + 3));

        private State state;
        private RxKind rxKind;
        private bool busy, resetLow, warmSleep, dutySleeping, listening, locked, txPacket, firing;
        private bool ignore, waking, busyAtStart, fromMonitor;
        private bool rtcRunning, rtcStale, busyPulledUp;
        private Line busyDriven = Line.Unknown, dio1Driven = Line.Unknown;
        private ulong modeEpoch, busyToken, rtcEpoch, session;
        private ulong resetSince, sleepSettled, searchSince, cadStart;
        private byte cmdStatus, packetType, fallback, deviceSel, ramp, txBase, rxBase, rxPointer, rxStart, rxLength;
        private byte rssiPacket, snrPacket, signalRssiPacket;
        private ushort irq, irqMask, dio1Mask, errors, rxCount, crcCount, headerCount;
        private bool typeSet, modulationSet, packetSet, ldro, implicitHeader, crc, invertIq;
        private bool tcxoMode, dio2Switch, stopOnPreamble, cadExitRx;
        private int sf, codingRate, preamble, payloadLength, symbNum, cadSymbols, cadTimeout, seed;
        private double frequencyHz, bandwidthHz, tcxoVolts, tcxoDelayMicros, dutyRxMicros, dutySleepMicros;
        private Frame current, sending; // sending: our frame on the air
        private byte[] readData;
        private Random rng;
        private readonly List<byte> tx = new List<byte>();
        private readonly List<Frame> air = new List<Frame>();
        private readonly List<KeyValuePair<ulong, Action>> events = new List<KeyValuePair<ulong, Action>>();
        private readonly byte[] regs = new byte[0x10000];
        private readonly byte[] buffer = new byte[256];
        private readonly IMachine machine;
        private readonly Apollo3_GPIO gpio;
        private readonly Apollo3_Clock clock;
        private readonly LimitTimer timer;
        private readonly int dio1Pad, busyPad, resetPad, antennaPad;

        private static int instances;

        // Typical values of table 8-2 and the text. Leaving an active mode is not in the table, UNVERIFIED.
        private const double StartMicros = 3500, WarmMicros = 340, SleepEnterMicros = 500, LeaveMicros = 15;
        private const double CalibrateMicros = 3500, ImageMicros = 1000, DutyOverheadMicros = 500, RtcMicros = 15.625;
        private const byte LoRa = 1;
        private const ushort TxDoneIrq = 1, RxDoneIrq = 2, PreambleIrq = 4, HeaderValidIrq = 0x10, HeaderErrIrq = 0x20;
        private const ushort CrcErrIrq = 0x40, CadDoneIrq = 0x80, CadDetectedIrq = 0x100, TimeoutIrq = 0x200;
        private const ushort ImgCalibErr = 0x10, XoscStartErr = 0x20;
        private static readonly double[] RampMicros = { 10, 20, 40, 80, 200, 800, 1700, 3400 };
        private static readonly double[] TcxoVolts = { 1.6, 1.7, 1.8, 2.2, 2.4, 2.7, 3.0, 3.3 };

        private static readonly Dictionary<int, double> Bandwidths = new Dictionary<int, double>
        {
            { 0x00, 125000.0 / 16 }, { 0x08, 125000.0 / 12 }, { 0x01, 125000.0 / 8 }, { 0x09, 125000.0 / 6 },
            { 0x02, 31250 }, { 0x0A, 125000.0 / 3 }, { 0x03, 62500 }, { 0x04, 125000 }, { 0x05, 250000 }, { 0x06, 500000 }
        };

        // Table 12-1
        private static readonly Dictionary<int, byte> ResetValues = new Dictionary<int, byte>
        {
            { 0x06B8, 0x01 }, { 0x06BC, 0x1D }, { 0x06BD, 0x0F }, { 0x06BE, 0x10 }, { 0x06BF, 0x21 }, { 0x0736, 0x0D },
            { 0x0740, 0x14 }, { 0x0741, 0x24 }, { 0x0806, 0x20 }, { 0x0889, 0x01 }, { 0x088F, 0x0C }, { 0x08AC, 0x94 },
            { 0x08D8, 0xC8 }, { 0x08E7, 0x18 }, { 0x0911, 0x05 }, { 0x0912, 0x05 }, { 0x0920, 0x01 }
        };

        // Name, read command, parameter bytes. A read takes any number of NOPs after its data.
        private static readonly Dictionary<byte, Command> Commands = new Dictionary<byte, Command>
        {
            { 0x00, new Command("ResetStats", false, 6, 6) },
            { 0x02, new Command("ClearIrqStatus", false, 2, 2) },
            { 0x07, new Command("ClearDeviceErrors", false, 1, 2) }, // table 13-87 has two bytes, table 11-5 one
            { 0x08, new Command("SetDioIrqParams", false, 8, 8) },
            { 0x0D, new Command("WriteRegister", false, 2, int.MaxValue) },
            { 0x0E, new Command("WriteBuffer", false, 1, int.MaxValue) },
            { 0x10, new Command("GetStats", true, 7, int.MaxValue) },
            { 0x11, new Command("GetPacketType", true, 2, int.MaxValue) },
            { 0x12, new Command("GetIrqStatus", true, 3, int.MaxValue) },
            { 0x13, new Command("GetRxBufferStatus", true, 3, int.MaxValue) },
            { 0x14, new Command("GetPacketStatus", true, 4, int.MaxValue) },
            { 0x15, new Command("GetRssiInst", true, 2, int.MaxValue) },
            { 0x17, new Command("GetDeviceErrors", true, 3, int.MaxValue) },
            { 0x1D, new Command("ReadRegister", true, 3, int.MaxValue) },
            { 0x1E, new Command("ReadBuffer", true, 2, int.MaxValue) },
            { 0x80, new Command("SetStandby", false, 1, 1) },
            { 0x82, new Command("SetRx", false, 3, 3) },
            { 0x83, new Command("SetTx", false, 3, 3) },
            { 0x84, new Command("SetSleep", false, 1, 1) },
            { 0x86, new Command("SetRfFrequency", false, 4, 4) },
            { 0x88, new Command("SetCadParams", false, 7, 7) },
            { 0x89, new Command("Calibrate", false, 1, 1) },
            { 0x8A, new Command("SetPacketType", false, 1, 1) },
            { 0x8B, new Command("SetModulationParams", false, 4, 8) },
            { 0x8C, new Command("SetPacketParams", false, 6, 9) },
            { 0x8E, new Command("SetTxParams", false, 2, 2) },
            { 0x8F, new Command("SetBufferBaseAddress", false, 2, 2) },
            { 0x93, new Command("SetRxTxFallbackMode", false, 1, 1) },
            { 0x94, new Command("SetRxDutyCycle", false, 6, 6) },
            { 0x95, new Command("SetPaConfig", false, 4, 4) },
            { 0x96, new Command("SetRegulatorMode", false, 1, 1) },
            { 0x97, new Command("SetDIO3AsTcxoCtrl", false, 4, 4) },
            { 0x98, new Command("CalibrateImage", false, 2, 2) },
            { 0x9D, new Command("SetDIO2AsRfSwitchCtrl", false, 1, 1) },
            { 0x9F, new Command("StopTimerOnPreamble", false, 1, 1) },
            { 0xA0, new Command("SetLoRaSymbNumTimeout", false, 1, 1) },
            { 0xC0, new Command("GetStatus", true, 1, int.MaxValue) },
            { 0xC1, new Command("SetFs", false, 0, 0) },
            { 0xC5, new Command("SetCad", false, 0, 0) },
            { 0xD1, new Command("SetTxContinuousWave", false, 0, 0) },
            { 0xD2, new Command("SetTxInfinitePreamble", false, 0, 0) }
        };

        private enum State
        {
            Reset,
            Startup,
            Sleep,
            StdbyRc,
            StdbyXosc,
            Fs,
            Tx,
            Rx
        }

        private enum RxKind
        {
            None,
            Single,
            Timed,
            Continuous,
            Duty,
            Cad,
            CadRx
        }

        private class Command
        {
            public Command(string name, bool read, int min, int max)
            {
                Name = name;
                Read = read;
                Min = min;
                Max = max;
            }

            public string Name { get; }
            public bool Read { get; }
            public int Min { get; }
            public int Max { get; }
        }

        private class Frame
        {
            // Time of the end of this many symbols, in cycles of the clock
            public ulong At(double symbols) => Start + (ulong)(symbols * SymbolTicks);

            public double SymbolTicks => (1 << Sf) / BandwidthHz * Apollo3_Clock.TicksPerSecond;
            private double SyncSymbols => Sf <= 6 ? 6.25 : 4.25;
            public ulong HeaderEnd => At(Preamble + SyncSymbols + (Implicit ? 0 : 8));
            public ulong End => At(Symbols);
            // End of what went out
            public ulong Until => Math.Min(End, Cut);

            // Section 6.1.4 of rev 2.1. Long interleaving is not in it: 4/5, 4/6 and 4/8 as without, UNVERIFIED.
            public double Symbols
            {
                get
                {
                    var cr = CodingRate <= 4 ? CodingRate : CodingRate == 7 ? 4 : CodingRate - 4;
                    var bits = 8 * Payload.Length + (Crc ? 16 : 0) - 4 * Sf + (Implicit ? 0 : 20);
                    var perSymbol = 4 * Sf;
                    if(Sf > 6)
                    {
                        bits += 8;
                        perSymbol = 4 * (Ldro ? Sf - 2 : Sf);
                    }
                    return Preamble + SyncSymbols + 8 + Math.Ceiling(Math.Max(bits, 0) / (double)perSymbol) * (cr + 4);
                }
            }

            public double FrequencyHz, BandwidthHz;
            public int Sf, CodingRate, Sync, Preamble;
            public bool Ldro, Implicit, Crc, InvertIq, Collided;
            public byte[] Payload;
            public ulong Start, SentNs, LockSession = ulong.MaxValue, Cut = ulong.MaxValue;
            public IRadio Sender;
        }
    }
}
