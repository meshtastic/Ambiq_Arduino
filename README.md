# Arduino core for Ambiq Apollo

Arduino core for the Ambiq Apollo3 Blue and Apollo510 series, built on the Ambiq HAL and FreeRTOS. It does not use Zephyr or mbed. PlatformIO only, through `platform-ambiq`.

**Status:** scaffolding. Blink compiles for all boards and has not run on hardware. The clock setup and FreeRTOS are missing, and there is no serial, SPI, I2C or BLE yet.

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
| `system/` | Third-party code, unmodified. The HAL and littlefs are submodules, FreeRTOS is a copy of the files we need |

## Build

Clone this repo and `platform-ambiq` next to each other:

```
git -C Ambiq_Arduino submodule update --init --depth 1
pio run -d platform-ambiq/examples/blink
```

See [LICENSES.md](LICENSES.md) for third-party code.
