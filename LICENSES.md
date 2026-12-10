# Licenses

Firmware that uses this core is combined with GPL-3.0 code (Meshtastic). Everything linked into the image needs a compatible license.

| Component | Where | License | Form |
|---|---|---|---|
| Core, libraries, variants, tests | `cores/`, `libraries/` except NimBLE-Arduino, `variants/`, `test/` | LGPL-2.1-or-later | source |
| Arduino API: `Print`, `Printable`, `Stream`, `WString`, `WCharacter`, `avr/` | `cores/ambiq/` | LGPL-2.1-or-later, `avr/pgmspace.h` MIT | source, copied from [`nRF54_Arduino`](https://github.com/meshtastic/nRF54_Arduino) at `29c49033`, some files fixed |
| `am_mcu_apollo.h` for Apollo5 | `cores/ambiq/soc/apollo5/` | BSD-3-Clause, derived from the Ambiq HAL | source |
| Ambiq HAL and device headers | `system/hal_ambiq` | BSD-3-Clause, with the exceptions below | source |
| Apollo3 BLE controller patches | `am_hal_ble.c`, `am_hal_ble_patch*.c` in the HAL | BSD-3-Clause | **binary data in C**: patches that the HAL loads into the BLE controller core, not run on the Cortex-M4. Ambiq publishes no source |
| NimBLE-Arduino 2.6.0 with the NimBLE host, subset | `libraries/NimBLE-Arduino` | Apache-2.0; `os/queue.h` and parts of `os_mbuf.c` BSD-3-Clause (UC Berkeley); TinyCrypt BSD-3-Clause (Intel), `ecc*` also BSD-2-Clause (K. MacKay), `ctr_prng` BSD-2-Clause (C. Morrison); `HIDTypes.h` and `HIDKeyboardTypes.h` MIT (mbed.org); `ble_aes_ccm`, `ble_ead` and `ble_esp_*` Unlicense OR CC0-1.0 (Espressif) | source, copied and patched, see `libraries/NimBLE-Arduino/AMBIQ.md` |
| Apollo3 HCI transport | `libraries/NimBLE-Arduino/src/nimble/nimble/transport/apollo3` | Apache-2.0, from mynewt-nimble | source, rewritten for FreeRTOS |
| FreeRTOS kernel V11.3.3, subset | `system/FreeRTOS-Kernel` | MIT | source, copied |
| littlefs v2.11.3 | `system/littlefs` | BSD-3-Clause | source |
| CMSIS core headers | PlatformIO package `framework-cmsis` | Apache-2.0 | source |
| newlib, libgcc, libstdc++ | toolchain | BSD style; GPL-3.0 with the GCC runtime exception | library |

## Not to be used

| Component | Reason |
|---|---|
| `am_hal_cc312*` (Apollo510, Apollo510L) and `am_hal_i3c.c` (Apollo510L) in `system/hal_ambiq` | No license text. `platform-ambiq` does not compile them, and our `am_mcu_apollo.h` does not include them |
| `am_hal_dsi.c` | The Apollo510L version needs the NemaGFX library, which is binary only. `platform-ambiq` does not compile it |
| `components/bluetooth/ble_fw_image*.h` in `system/hal_ambiq` | Firmware of external BLE controllers as binary data, no license header. Not compiled |
| `components/graphics/NemaGFX_SDK/**/*.a` in `system/hal_ambiq` | Binary only. Not linked |
| `mcu/apollo330P/**/libam_hal.{a,lib}` in `system/hal_ambiq` | Binary only. Not linked |
| `tools/` in `system/hal_ambiq` | Host scripts, sample keys and `.bin` data. Not compiled |
| AmbiqSuite download | Its terms rule out use with GPL code |
| RAK RUI3 | Limited to RAK products. Use it for facts such as pin numbers only |
| Cordio copies in RUI3 and neuralSPOT | Contain files marked as proprietary |
