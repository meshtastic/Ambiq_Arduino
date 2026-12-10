# NimBLE-Arduino in this core

A copy of [NimBLE-Arduino](https://github.com/h2zero/NimBLE-Arduino) 2.6.0 (`f935837`), Apache-2.0, converted to LF line endings. It has to track upstream; see the Renovate TODO in `AGENTS.md`.

The BLE controller of the Apollo3 is inside the chip, outside NimBLE. The NimBLE host reaches it through an HCI transport over the BLE interface of the Ambiq HAL.

## Removed

Unused here, and written for "every chip that is not an ESP32 is an nRF5":

- `src/nimble/nimble/controller`, `src/nimble/nimble/drivers` (the controller of NimBLE and its nRF radio drivers)
- `src/nimble/esp_port`, `src/nimble/nimble/transport/esp_ipc`, `esp_ipc_legacy`, `nrf5340`
- `src/nimble/porting/nimble/src/hal_timer.c`, `os_cputime.c`, `os_cputime_pwr2.c` (timers of the controller, nRF only)
- `src/nimble/nimble/host/mesh` (stale code that does not compile without its own settings)

Not part of the library build:

- `README.md`, `CHANGELOG.md`, `docs/`, `examples/`, `.github/`, `.clang-format`, `.gitignore`

## Added

- `src/nimble/nimble/host/store/config/src/ble_store_ambiq.cpp`: keeps the bonds in the internal file system of the core (files `/nimble_*`), in place of the Mynewt config store or the NVS of the ESP32.
- `src/nimble/nimble/transport/apollo3/src/apollo3_ble_hci.c`: the HCI transport, from mynewt-nimble `nimble/transport/apollo3`, rewritten for FreeRTOS. It starts the radio on the first HCI command, sets the device address from the chip ID after each HCI Reset of the host (the reset restores a default that is the same on every chip), and provides `ble_phy_tx_power_set/get()` for `NimBLEDevice::setPower()`.

The settings are in `cores/ambiq/ext_nimble_config.h`, which NimBLE-Arduino includes on every chip except the ESP32. The core also provides `freertos/*.h` (the include path of the ESP32 and nRF5 cores), `uxGetCriticalNestingDepth()` and `Stream::getTimeout()`.

## Patched

Each change is marked with `Ambiq:` in the source.

| File | Change |
|---|---|
| `src/nimble/porting/nimble/include/syscfg/syscfg.h` | The generated defaults behind `#if 0` apply when the core defines `NIMBLE_SYSCFG_DEFAULTS` |
| `src/nimble/porting/npl/freertos/include/nimble/nimble_npl_os.h` | Includes `ext_nimble_config.h` and keeps its `NIMBLE_CFG_CONTROLLER`; an event queue of 32 as on the ESP32, since a full queue blocks the HCI task |
| `src/nimble/porting/npl/freertos/src/npl_os_freertos.c` | The nRF interrupt hooks only with `NIMBLE_CFG_CONTROLLER`, else `am_mcu_apollo.h` for the CMSIS registers |
| `src/nimble/nimble/host/store/config/src/ble_store_config_conf.c` | Not compiled on the Ambiq core, which has `ble_store_ambiq.cpp` |
| `src/nimble/nimble/host/src/ble_gap.c` | The disconnect event of a peripheral connection is sent even when the connect event was not. This copy reports a connection only after the remote version and features arrive, and dropped the disconnect otherwise, so a read the controller did not answer left the application connected forever, without advertising. Reporting the connection at once instead, as mynewt-nimble does, was tried: most links then failed with MIC errors, probably because the data length request then runs into the encryption start (not verified) |
| `src/NimBLEDevice.cpp` | `ble_phy.h` only with `NIMBLE_CFG_CONTROLLER`, else the declarations of the transport's functions |
