#!/usr/bin/env python3
# SPDX-License-Identifier: LGPL-2.1-or-later
"""Runs a firmware for the RAK11720 in Renode 1.17.1 and checks it.

    run.py <renode executable> <test> <firmware.elf>

The tests selftest and peripherals are for the sketches in this folder, the others for the examples of platform-ambiq
with the same name. Each one runs several times, with different faults of the hardware.

Proves the logic of the core. Proves nothing about clocks, currents or the timing of the real parts.
"""
import base64
import os
import pathlib
import re
import subprocess
import sys
import time
import xmlrpc.client

HERE = pathlib.Path(__file__).resolve().parent
PORT = int(os.environ.get("RENODE_PORT", 9999))  # a different one for each run at the same time
NOWHERE = 0x30000000  # no memory here, for the test of the hard fault


class Renode:
    def __init__(self, exe):
        self.proc = subprocess.Popen(
            [str(pathlib.Path(exe).resolve()), "--disable-gui", "--plain", "--config", str(HERE / "renode.cfg"),
             "--robot-server-port", str(PORT)],
            stdout=open(HERE / "renode.log", "w"), stderr=subprocess.STDOUT)
        self.server = xmlrpc.client.ServerProxy("http://localhost:%d/" % PORT)
        for _ in range(60):
            try:
                self.server.get_keyword_names()
                return
            except OSError:
                time.sleep(1)
        raise RuntimeError("Renode does not answer")

    def keyword(self, name, *args):
        result = self.server.run_keyword(name, list(args))
        if result["status"] != "PASS":
            raise AssertionError("%s%s: %s" % (name, args, result.get("error")))
        return result.get("return")

    def command(self, text):
        return self.keyword("ExecuteCommand", text).strip()

    def number(self, text):
        return int(self.command(text), 0)

    def start(self, elf, log, *setup):
        """Loads a fresh machine. The emulation only runs inside run()."""
        self.keyword("ResetEmulation")
        self.command("include @%s" % (HERE / "apollo3.cs").as_posix())
        self.command('mach create "apollo3"')
        self.command("machine LoadPlatformDescription @%s" % (HERE / "apollo3.repl").as_posix())
        self.command("emulation SetGlobalAdvanceImmediately true")
        self.command("logFile @%s true" % log.as_posix())  # true: write at once
        for line in setup:
            self.command(line)
        self.command("sysbus LoadELF @%s" % pathlib.Path(elf).resolve().as_posix())
        # Stands in for the bootloader: the CPU starts at address 0 and goes on with the application, also after a reset
        for offset in (0, 4):
            self.command("sysbus WriteDoubleWord %d `sysbus ReadDoubleWord %d`" % (offset, 0x14000 + offset))
        self.command("sysbus.cpu VectorTableOffset 0")

    def run(self, seconds):
        self.command('emulation RunFor "%s"' % seconds)

    def output(self):
        return base64.b64decode(self.command("sysbus.uart0 Output")).decode("ascii", "replace")

    def symbol(self, name):
        return self.number('sysbus ReadDoubleWord `sysbus GetSymbolAddress "%s"`' % name)


def check_log(renode, log):
    renode.command('log "end of the test"')  # Renode writes the log in another thread
    for _ in range(100):
        text = log.read_text(errors="replace")
        if "end of the test" in text:
            break
        time.sleep(0.1)
    assert "Machine started" in text and "end of the test" in text, "log is not complete"
    bad = [line for line in text.splitlines()
           if ("[ERROR]" in line or "non existing" in line or "unhandled" in line.lower()
               or "isn't supported by the peripheral" in line)  # wrong access width
           and "0x%x" % NOWHERE not in line and not (renode.allowed and renode.allowed in line)]
    assert not bad, "\n".join(bad[:20])


def hello(renode, elf, log, *setup):
    renode.start(elf, log, *setup)
    renode.run(20.5)
    lines = re.findall(r"tick (\d+) millis (\d+) micros (\d+)", renode.output())
    assert len(lines) >= 20, renode.output()
    first = [int(x) for x in lines[0]]
    for i, line in enumerate(lines):
        tick, ms, us = (int(a) - b for a, b in zip(line, first))
        assert tick == i * 1024 and abs(ms - i * 1000) <= 1 and abs(us - i * 1000000) < 200, (i, line)
    divisor = [renode.number("sysbus.uart0 ReadDoubleWord %d" % r) for r in (0x24, 0x28)]
    assert divisor == [13, 1], divisor

    # Input comes back with the next line. Long enough to need more than one interrupt.
    text = "The quick brown fox jumps over the lazy dog 0123456789"
    for c in text:
        renode.command("sysbus.uart0 WriteChar %d" % ord(c))
    renode.run(1.1)
    assert text in renode.output(), renode.output()[-200:]

    sleeps = renode.symbol("g_am_hal_sysctrl_sleep_count")
    renode.run(10)
    sleeps = renode.symbol("g_am_hal_sysctrl_sleep_count") - sleeps
    assert 10 <= sleeps <= 200, "%d sleeps in 10 s" % sleeps
    print("  %d lines, %d sleeps in 10 s" % (len(lines), sleeps))

    # A jump to nowhere must print the hard fault (exception 3) and reset
    renode.command("sysbus.cpu PC 0x%x" % NOWHERE)
    renode.run(1.5)
    after = renode.output().rpartition("abort: ")[2]
    assert re.match(r"\w+:3\s+hello", after), renode.output()[-200:]


def selftest(renode, elf, log, *setup):
    renode.start(elf, log, *setup)
    for _ in range(60):
        renode.run(1)
        if "selftest done" in renode.output():
            break
    out = renode.output()
    print("  " + "\n  ".join(line for line in out.splitlines() if re.match("PASS|FAIL|selftest|assert|abort", line)))
    assert "selftest done, 0 failed" in out, out[-600:]
    line = "This text is sent with interrupts off and is longer than the buffer in total.\r\n"
    assert line * 8 in out, "output with interrupts off"
    # Two tasks send long blocks at the same time. Each write() must arrive complete and in one piece.
    blocks = re.findall(r"<([AB])(.*?)>", out, re.S)
    assert len(blocks) == 8 and all(body == who.lower() * 700 for who, body in blocks), [(w, len(b)) for w, b in blocks]


def deepsleep(renode, elf, log, *setup):
    renode.start(elf, log, *setup)
    renode.run(20)
    assert renode.output().rstrip().endswith("asleep for 30 s"), renode.output()
    sleeps = renode.symbol("g_am_hal_sysctrl_sleep_count")
    powered = renode.number("sysbus ReadDoubleWord 0x40021008")
    retained = renode.number("sysbus ReadDoubleWord 0x4002100C")
    swo = renode.number("sysbus ReadDoubleWord 0x40020250")
    deep = renode.number("sysbus ReadDoubleWord 0xE000ED10") & 4
    assert powered == 0 and swo & 1 == 0 and deep, (hex(powered), hex(swo), deep)
    print("  asleep with no peripheral powered, MEMPWDINSLEEP 0x%08x" % retained)
    renode.run(15)
    assert renode.symbol("g_am_hal_sysctrl_sleep_count") == sleeps, "woke up during the sleep"
    renode.run(10)
    slept = re.search(r"slept (\d+) ms", renode.output())
    assert slept and 30000 <= int(slept[1]) <= 30002, renode.output()


def wait_for(renode, text, seconds, step=0.1):
    for _ in range(int(seconds / step)):
        if text in renode.output():
            return renode.output()
        renode.run(step)
    raise AssertionError("no '%s' in %s" % (text, renode.output()[-600:]))


def play_peripherals(renode):
    """Plays the outside world for the sketch and returns its output."""
    wait_for(renode, "waiting for an edge on pad 2", 10)
    renode.run(0.5)
    sleeps = renode.symbol("g_am_hal_sysctrl_sleep_count")
    renode.run(0.5)
    assert renode.symbol("g_am_hal_sysctrl_sleep_count") == sleeps, "does not sleep"
    renode.command("sysbus.gpio OnGPIO 2 false")
    renode.run(0.01)
    renode.command("sysbus.gpio Release 2")

    # What the device on SPI sees
    for i, clock in enumerate([48000000, 16000000, 8000000, 8000000, 4000000, 375000, 250000, 93750]):
        wait_for(renode, "SPI settings %d" % i, 90, 0.02)
        seen = [renode.command("sysbus.gpio.spidevice1 " + x) for x in ("ClockHz", "Mode", "LsbFirst")]
        assert [int(seen[0], 0), int(seen[1], 0), seen[2]] == [clock, i & 3, str(i >= 4)], (i, seen)
    received = renode.command("sysbus.gpio.spidevice1 Received").lower().split()
    assert received == ["c000"] + ["01"] * 4 + ["80"] * 4, received

    device = "sysbus.gpio.i2cbus.registers "
    stretch = renode.command(device + "StretchMicros"), renode.command(device + "Stretch")
    wait_for(renode, "I2C no answer in the data", 90, 0.02)
    renode.command(device + "NakAfter 5")
    wait_for(renode, "I2C holds the clock", 90, 0.02)
    renode.command(device + "Stretch Data")
    renode.command(device + "StretchMicros 0xFFFFFFFF")
    wait_for(renode, "I2C lets go", 90, 0.02)
    renode.command(device + "StretchMicros " + stretch[0])
    renode.command(device + "Stretch " + stretch[1])
    renode.command("sysbus.gpio.i2cbus EndStretch")

    out = wait_for(renode, " failed\r\n", 90)
    print("  " + "\n  ".join(x for x in out.splitlines()
                             if re.match("FAIL|SKIP|peripherals done|assert|abort|analog|I2C scan|start", x)))
    assert "peripherals done, 0 failed" in out and "SKIP" not in out, "see above"
    return out


def peripherals(renode, elf, log, *setup):
    setup = ("sysbus.gpio Connect 6 7", "sysbus.adc SE8 1.0", "sysbus.adc SE5 0.5") + setup
    renode.start(elf, log, *setup)
    out = play_peripherals(renode)
    values = re.search(r"analog 10 bit (\d+), 14 bit (\d+), 16 bit (\d+), 1.5 V (\d+), A1 (\d+)", out).groups()
    for value, expected, tolerance in zip(values, (512, 8192, 32768, 10923, 5461), (2, 25, 100, 25, 25)):
        assert abs(int(value) - expected) <= tolerance, (value, expected)
    assert renode.number("sysbus.gpio.i2cbus ClockHz") <= 400000
    devices = 2 if any("stretcher" in x for x in setup) else 1
    assert "I2C scan found %d devices" % devices in out, "wrong devices"
    assert re.search(r"start 1\b", out), "file system was not empty"

    # The file is still there in a new machine with the same flash
    image = log.with_suffix(".flash.log")
    renode.command("sysbus.fs Save @%s" % image.as_posix())
    check_log(renode, log)
    log = log.with_suffix(".2.log")
    renode.start(elf, log, *(x for x in setup if "FillWithNoise" not in x), "sysbus.fs Load @%s" % image.as_posix())
    assert re.search(r"start 2\b", play_peripherals(renode)), "file got lost"
    return log


def i2c_scan(renode, elf, log, *setup):
    renode.start(elf, log, *setup)
    out = wait_for(renode, "devices", 10)
    assert out == "device at 0x42\r\n1 devices\r\n", out
    renode.run(1)
    assert renode.number("sysbus ReadDoubleWord 0x40021008") == 0x80, "more than the UART has power"
    # A bus that stays blocked is reported, and works again when it is free
    for fault in ("HoldSclMicros", "SdaStuckClocks"):
        renode.command("sysbus.gpio.i2cbus %s -1" % fault)
        before = len(renode.output())
        renode.run(5.5)
        assert "bus error 5" in renode.output()[before:], (fault, renode.output()[before:])
        renode.command("sysbus.gpio.i2cbus %s 0" % fault)
        before = len(renode.output())
        renode.run(5.5)
        assert "device at 0x42\r\n1 devices" in renode.output()[before:], (fault, renode.output()[before:])


def spi_loopback(renode, elf, log, *setup):
    renode.start(elf, log.with_suffix(".nowire.log"), *setup)
    renode.run(1)
    assert "error at" in renode.output(), "the sketch does not notice a missing wire"
    renode.start(elf, log, "sysbus.gpio Connect 6 7", *setup)
    renode.run(4)
    count = re.findall(r"(\d+) transfers, (\d+) errors", renode.output())
    assert count and int(count[-1][0]) > 500 and int(count[-1][1]) == 0, renode.output()[-300:]
    print("  %s transfers" % count[-1][0])


def pin_interrupt(renode, elf, log, *setup):
    renode.start(elf, log, *setup)
    renode.run(5.5)
    edges = re.findall(r"edge (\d+), the pin is (\w+)", renode.output())
    assert edges == [(str(i + 1), "low" if i % 2 else "high") for i in range(6)], renode.output()


def analog(renode, elf, log, *setup):
    renode.start(elf, log, "sysbus.adc SE8 1.3", *setup)
    renode.run(1)
    volts = re.search(r"pin ([\d.]+) V", renode.output())
    assert volts and abs(float(volts[1]) - 1.3) < 0.003, renode.output()


def random(renode, elf, log, *setup):
    keys = []
    for seed in (1, 2):
        renode.start(elf, log, "sysbus.adc Seed %d" % seed, *setup)
        renode.run(1)
        keys.append(re.search(r"getentropy ok in \d+ us: ([0-9A-F ]{95})", renode.output()))
        assert keys[-1], renode.output()
        check_log(renode, log)
    assert keys[0][1] != keys[1][1], "does not depend on the noise"
    print("  " + renode.output().splitlines()[0])
    # Never a key without noise
    for fault in ("sysbus.adc Sigma 0", "sysbus.pwrctrl NeverPowersUp 0x20"):
        renode.start(elf, log, fault)
        renode.run(1)
        assert "getentropy FAILED" in renode.output(), (fault, renode.output())
        check_log(renode, log)


def littlefs(renode, elf, log, *setup):
    renode.start(elf, log, *setup)
    renode.run(2)
    # Cut the power at every point of a start. The counter must go on from the last file that was saved.
    for n in range(1, 60):
        renode.command("sysbus.fs FailAfter %d" % n)
        renode.command("machine Reset")
        renode.run(1.5)
    starts = [int(x) for x in re.findall(r"start (\d+), saved ok", renode.output())]
    losses = renode.number("sysbus.fs PowerLosses")
    assert "NOT" not in renode.output() and "no file system" not in renode.output(), renode.output()[-600:]
    assert starts[0] == 1 and all(0 < b - a <= 2 for a, b in zip(starts, starts[1:])) and losses > 15, (losses, starts)
    print("  %d starts, %d power losses, %d page erases" % (starts[-1], losses, renode.number("sysbus.fs EraseOperations")))


TIMER = {
    "normal": [],
    "counter wraps after 2 s": ["sysbus.stimer StartCount 0xFFFF0000", "sysbus.stimer Reset"],
    "compare A skipped (ERR026)": ["sysbus.stimer SkipEvery 3"],
}
CASES = {
    "peripherals": {
        "normal": [],
        "timer faults": TIMER["compare A skipped (ERR026)"],
        "slow power switches": ["sysbus.pwrctrl LagMicros 15"],
        "old data in the file system area": ["sysbus.fs FillWithNoise"],
        "bad flash page": ["sysbus.fs BadPage 5"],
        "I2C device that stretches": ["sysbus.gpio.i2cbus.registers StretchMicros 300"],
        "I2C device that stretches for all": ["sysbus.gpio.i2cbus.stretcher Present true"],
        "received data after the status": ["sysbus.iom%d FifoLagMicros 5" % i for i in range(3)],
        "IO master keeps old commands": ["sysbus.iom2 DisableKeepsCommand true", "sysbus.iom2 LateStop true"],
    },
    "i2c_scan": {
        "normal": [],
        "without pull-ups on the board": ["sysbus.gpio.i2cbus ExternalPullUps false"],
        "SDA blocked after a reset": ["sysbus.gpio.i2cbus SdaStuckClocks 7"],
        "device cut off while it sends 0x55": ["sysbus.gpio.i2cbus SendingByte 0x55"],
        "device cut off while it sends 0x2c": ["sysbus.gpio.i2cbus SendingByte 0x2c"],
    },
}


def main():
    exe, test, elf = sys.argv[1:]
    cases = CASES.get(test, TIMER if test in ("selftest", "hello", "deepsleep") else {"normal": []})
    renode = Renode(exe)
    failed = 0
    try:
        for i, (name, setup) in enumerate(cases.items()):
            print("%s, %s" % (test, name))
            log = HERE / ("%s%d.log" % (test, i))
            # If the chip does not stop a command that hangs, the driver can only turn the power off
            renode.allowed = "Power turned off during a transfer" if "DisableKeepsCommand" in str(setup) else None
            try:
                log = globals()[test](renode, elf, log, *setup) or log  # the last one, if there are more
                check_log(renode, log)
                print("  ok")
            except AssertionError as e:
                failed += 1
                print("  FAILED: %s" % e)
    finally:
        renode.proc.kill()
    sys.exit(failed != 0)


if __name__ == "__main__":
    main()
