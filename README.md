# Arduino core for Ambiq Apollo

Arduino core for the Ambiq Apollo3 Blue and Apollo510 series, built on the Ambiq HAL and FreeRTOS. It does not use Zephyr or mbed. PlatformIO only, through `platform-ambiq`.

**Status:** nothing has run on hardware yet. On Apollo3, FreeRTOS, the time functions, GPIO, `Serial` and deep sleep work in the Renode emulator. The Apollo510 backend compiles, but has no clock setup and no `Serial`. There are no pin interrupts, ADC, SPI, I2C or BLE yet.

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

An open `Serial` port needs its clock and raises the sleep current. Call `Serial.end()` for the lowest current. The buffers have 256 bytes each way (`SERIAL_BUFFER_SIZE`).

## Test

`test/selftest` prints PASS or FAIL for each test on the serial port. The same image runs in Renode 1.17.1, together with the `hello` and `deepsleep` examples of `platform-ambiq`:

```
pio run -d Ambiq_Arduino/test/selftest
python Ambiq_Arduino/test/renode/run.py <renode> selftest Ambiq_Arduino/test/selftest/.pio/build/rak11720/firmware.elf
```

See [LICENSES.md](LICENSES.md) for third-party code.
