# Arduino core for Ambiq Apollo

Arduino core for the Ambiq Apollo3 Blue and Apollo510 series, built on the Ambiq HAL and FreeRTOS. It does not use Zephyr or mbed. PlatformIO only, through [`platform-ambiq`](https://github.com/meshtastic/platform-ambiq).

**Status:** on Apollo3, everything below works in the Renode emulator, and so does the SX1262 of the RAK11720 with RadioLib 7.8.1. On a RAK11722 (2026-12-09): serial, timing, the peripheral self-test, the SX1262, and BLE with NimBLE-Arduino 2.6.0 (`libraries/NimBLE-Arduino`, not in the emulator). Current draw is not measured yet. The Apollo510 backend compiles, but has only pins and FreeRTOS. There is no sound output yet.

| Board | SoC | Backend |
|---|---|---|
| `rak11720` | Apollo3 Blue | `soc/apollo3` |
| `apollo510_evb` | Apollo510 | `soc/apollo5` |
| `apollo510dL_evb` | Apollo510D Lite | `soc/apollo5` |

## Layout

| Path | Content |
|---|---|
| `cores/ambiq/` | Arduino API, shared by all SoCs |
| `cores/ambiq/soc/` | Startup, vector table and linker sections, shared |
| `cores/ambiq/soc/<family>/` | SoC backend: clocks, pin setup, memory map, interrupt list |
| `libraries/` | `SPI`, `Wire`, `InternalFileSystem` |
| `libraries/NimBLE-Arduino/` | NimBLE-Arduino, a patched copy. See its [AMBIQ.md](libraries/NimBLE-Arduino/AMBIQ.md) |
| `variants/<board>/` | Pin names. A pin number is the pad number of the SoC |
| `test/` | Self-test for the board and the emulator |
| `system/` | Third-party code, unmodified. The HAL and littlefs are submodules, FreeRTOS is a copy of the files we need |

## Build

Clone this repo and [`platform-ambiq`](https://github.com/meshtastic/platform-ambiq) next to each other. Clone this repo with `--recurse-submodules`, or fetch the submodules afterwards:

```
git -C Ambiq_Arduino submodule update --init --depth 1
pio run -d platform-ambiq/examples/blink
```

The release and tag archives of GitHub do not contain the submodules `system/hal_ambiq` and `system/littlefs`. Install the core from its `.git` URL, as `platform-ambiq` does.

## Sketches

`setup()` and `loop()` run in a FreeRTOS task with priority 1 and a stack of 2048 words (`LOOP_STACK_SZ`). When all tasks wait, the chip goes to deep sleep, so a `loop()` without `delay()` never lets it sleep.

| Feature | Good to know |
|---|---|
| `Serial`, `Serial1` | An open port needs its clock and raises the sleep current. Call `Serial.end()` for the lowest current. The buffers have 256 bytes each way (`SERIAL_BUFFER_SIZE`) |
| `attachInterrupt()` | `RISING`, `FALLING` and `CHANGE`, no levels. Handlers may call FreeRTOS functions that end in `FromISR` |
| `analogRead()` | 14 bits, 10 by default. The range is 2.0 or 1.5 V, not the supply |
| `random()` | The same sequence after every start, until `randomSeed()`. For keys use `getentropy()`, which hashes the noise of the ADC (measured on one module, see `analog.c`) |
| `SPI`, `SPI1` | Full duplex, polling. Tasks that share a bus need their own lock. The hardware has power between `beginTransaction()` and `endTransaction()` |
| `Wire` | Master with 100 or 400 kHz, up to 256 bytes per transfer. One task at a time |
| `InternalFS` | LittleFS with 96 KB, API of the Adafruit nRF cores. Can be used from several tasks. Writing stops everything else for up to 20 ms at a time |

**The first `InternalFS.begin()` on a RAK module formats an area where RAK's firmware keeps its factory data. `NimBLEDevice::init()` calls it too (the bonds are kept in `InternalFS`), and so does `test/peripherals`.** Back up the flash before.

## Test

`test/selftest` and `test/peripherals` print PASS or FAIL for each test on the serial port. The same images run in Renode 1.17.1, and so do the examples of `platform-ambiq` except `blink` and `ble_peripheral` (no BLE in the emulator). `deepsleep` runs there only in its env `rak11720`, not in `rak11720_power_off`. The env `rak11720_tick_wrap` of `test/selftest` starts shortly before the FreeRTOS tick count wraps. `test/renode/sx1262.cs` is a model of the radio, written from its datasheet. `lora_pingpong` runs on two emulated boards that share the air:

```
pio run -d Ambiq_Arduino/test/selftest
python Ambiq_Arduino/test/renode/run.py <renode> selftest Ambiq_Arduino/test/selftest/.pio/build/rak11720/firmware.elf
```

## License

Copyright (c) 2026 Thomas Göttgens

This library is free software. You can redistribute and modify it under the terms of the GNU Lesser General Public License as published by the Free Software Foundation, version 2.1 or (at your option) any later version. It comes without any warranty. The license text is in [LICENSE](LICENSE).

See [LICENSES.md](LICENSES.md) for third-party code.
