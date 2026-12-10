# Arduino core for Ambiq Apollo

Arduino core for the Ambiq Apollo3 Blue and Apollo510 series, built on the Ambiq HAL and FreeRTOS. It does not use Zephyr or mbed. PlatformIO only, through `platform-ambiq`.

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
| `variants/<board>/` | Pin names. A pin number is the pad number of the SoC |
| `test/` | Self-test for the board and the emulator |
| `system/` | Third-party code, unmodified. The HAL and littlefs are submodules, FreeRTOS is a copy of the files we need |

## Build

Clone this repo and `platform-ambiq` next to each other:

```
git -C Ambiq_Arduino submodule update --init --depth 1
pio run -d platform-ambiq/examples/blink
```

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

**The first `InternalFS.begin()` on a RAK module formats an area where RAK's firmware keeps its factory data.** Back up the flash before.

## Test

`test/selftest` and `test/peripherals` print PASS or FAIL for each test on the serial port. The same images run in Renode 1.17.1, and so do the examples of `platform-ambiq` except `blink`. `test/renode/sx1262.cs` is a model of the radio, written from its datasheet. `lora_pingpong` runs on two emulated boards that share the air:

```
pio run -d Ambiq_Arduino/test/selftest
python Ambiq_Arduino/test/renode/run.py <renode> selftest Ambiq_Arduino/test/selftest/.pio/build/rak11720/firmware.elf
```

See [LICENSES.md](LICENSES.md) for third-party code.
