#!/usr/bin/env python3
# SPDX-License-Identifier: LGPL-2.1-or-later
"""Runs a firmware for the RAK11720 in Renode 1.17.1 and checks it.

    run.py <renode executable> selftest <firmware.elf>
    run.py <renode executable> hello <firmware.elf>
    run.py <renode executable> deepsleep <firmware.elf>

Proves the logic of startup, kernel, tick and serial driver. Proves nothing about clocks, currents, pins or the timing
of the real parts.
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


def check_log(log):
    text = log.read_text(errors="replace")
    assert "Machine started" in text, "no log"
    bad = [line for line in text.splitlines()
           if ("[ERROR]" in line or "non existing" in line or "unhandled" in line.lower()
               or "isn't supported by the peripheral" in line)  # wrong access width
           and "0x%x" % NOWHERE not in line]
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


def main():
    exe, test, elf = sys.argv[1:]
    cases = {
        "normal": [],
        "counter wraps after 2 s": ["sysbus.stimer StartCount 0xFFFF0000", "sysbus.stimer Reset"],
        "compare A skipped (ERR026)": ["sysbus.stimer SkipEvery 3"],
    }
    renode = Renode(exe)
    failed = 0
    try:
        for i, (name, setup) in enumerate(cases.items()):
            print("%s, %s" % (test, name))
            log = HERE / ("%s%d.log" % (test, i))
            try:
                globals()[test](renode, elf, log, *setup)
                check_log(log)
                print("  ok, compare A skipped %d times" % renode.number("sysbus.stimer Skipped"))
            except AssertionError as e:
                failed += 1
                print("  FAILED: %s" % e)
    finally:
        renode.proc.kill()
    sys.exit(failed != 0)


if __name__ == "__main__":
    main()
