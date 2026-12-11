# Agent guide

Arduino core for Ambiq Apollo3 and Apollo510, consumed only through `platform-ambiq`. See `README.md` for the layout.

## Rules

- Ambiq HAL and FreeRTOS only. No Zephyr, no mbed.
- PlatformIO only. Do not add `boards.txt` or `platform.txt`.
- Never edit files under `system/`. The HAL and littlefs are submodules, FreeRTOS is an unmodified copy.
- New third-party code needs a row in `LICENSES.md`. Binary blobs or vendor-only licenses need the maintainer's approval first.
- Code that differs per SoC goes in `cores/ambiq/soc/<family>/`, everything else is shared. A change to the shared layer updates both backends in the same commit.
- Compiler flags, include paths and the list of compiled HAL files live in `platform-ambiq/builder/frameworks/arduino.py`.
- No em dashes in docs or comments. No AI attribution in commits.
- Run `test/renode/run.py` with `selftest` (both envs), `peripherals`, `hello` and `deepsleep` after every change to the core, and with the example of the same name after a change to a library. A fix starts with a test that fails.
- Write the model of a peripheral from the datasheet, not from our driver. If in doubt, make it stricter than the chip.

## Easy to break

- **Linking:** the builder links the core as objects, not as a library. From a library the linker drops files that only replace a weak or libc function, without a message. Functions that only libc calls also need `__attribute__((used))`.
- **Sleep:** only through `am_hal_sysctrl_sleep()`, which has the workaround for erratum ERR028, and with PRIMASK set and BASEPRI at 0.
- **System timer on Apollo3:** it can skip a compare (ERR026), and reads may add counts. Keep compare B, and do not read the timer in `millis()` without need. It restarts at every boot, because RAK's bootloader stops it. Clear the compare status only after the new compares are set: an old compare can match until the HAL turns it off. Read the status back before clearing the NVIC, or the NVIC sees the line still up.
- **`s_now` and `s_tick` in `tick.c`:** read them together only with interrupts masked.
- **UART:** its transmit interrupt comes when the FIFO drains to the trigger level, not while it is empty. Fill the FIFO before waiting for it.
- **IO masters on Apollo3:** without the HAL, whose driver needs 12 KB of RAM and can hang. Status, FIFO level and end of command lag behind each other, so wait for all three. Fill the FIFO before the command, and empty it after each one. Registers survive a power cycle if another IO master keeps the domain on.
- **I2C scan:** a write without data must not go through the IO master. If a device stretches the clock, it reports an answer for every address.
- **Flash writes:** with PRIMASK set, because vectors and handlers are in flash. In short pieces, because the UART has 32 bytes of buffer.
- **File system area:** any change of its place or size formats all devices. `CACHE_SIZE` must not become smaller.
- **`getentropy()`:** must fail if there is no noise. libc goes on with fixed numbers if `_kill()` returns.
- **Locks of libc:** empty in the toolchain. `__malloc_lock()` and the two wrapped functions in `main.cpp` replace those that we need.
- **SX1262:** RadioLib's `startReceiveDutyCycleAuto()` leaves the header out of the datasheet rule for the receive windows, so `lora_pingpong` computes its own. `begin()` gives the TCXO 5 ms, whatever `setTCXO()` sets later.
- **Radio model:** `test/renode/sx1262.cs` is as strict as the datasheet. If new radio code fails there, check the datasheet before relaxing the model.
- **Pull-ups on Apollo3:** `AM_HAL_GPIO_PIN_PULLUP_WEAK` is 1.5 kOhm on the 14 pads that can be I2C.
- **SCRATCH0 on Apollo3:** the HAL uses bits 0 and 1. Use SCRATCH1 for own flags.
- **Apollo3 stack top:** RAK's bootloader rejects an image whose initial stack pointer is the end of RAM. `apollo3.ld` ends RAM 8 bytes early.
- **Apollo3 page 0xFE000:** RAK's bootloader erases it before every application start.
- **Apollo510 Lite above 0x594000:** factory radio firmware. Never link or write there, and never offer a chip erase.
- **Reset_Handler:** enables the FPU before anything else runs. On the Cortex-M55, `memcpy` may use vector registers.
- **CMSIS:** the Apollo3 and Apollo510L HAL need CMSIS 6. `am_hal_tpiu.c` of the Apollo510 needs CMSIS 5 and is not compiled.

## Updating FreeRTOS

`system/FreeRTOS-Kernel` is a copy of the files we need from tag `V11.3.3`, unmodified and with the upstream paths. It is not a submodule because PlatformIO clones submodules with their full history, which is 126 MB for the kernel.

To update, replace every file, including `LICENSE.md`, with the one from the new tag. Add a new upstream file only if the build needs it.

**TODO: track upstream with a custom Renovate manager.** `renovate.json` in `meshtastic/platform-nordicnrf54` shows the pattern.

- Match `tskKERNEL_VERSION_NUMBER` in `include/task.h`, with datasource `github-tags` and package `FreeRTOS/FreeRTOS-Kernel`.
- Use the versioning `regex:^V(?<major>\d+)\.(?<minor>\d+)\.(?<patch>\d+)$`. `semver-coerced`, the setting in the Meshtastic firmware, does not fit: it reads the old tag `V202110.00-SMP` as 202110.0.0 and does not treat tags with an uppercase `V` as stable.
- Renovate changes only the version string. A CI job has to copy the files on the Renovate branch, or the pull request claims a version that it does not contain. The hosted Renovate app blocks `postUpgradeTasks` by default.

## Updating littlefs

Move the submodule to a release tag, and check that `LFS_DISK_VERSION` and `struct lfs_config` are the same. Then run `run.py` with `littlefs`, which cuts the power at every step of a save, and with `peripherals`.

## Updating the HAL

1. Move the `system/hal_ambiq` submodule to the new commit.
2. Compare the include list in `cores/ambiq/soc/apollo5/am_mcu_apollo.h` with both originals.
3. Compare `irqs_*.h` with the `IRQn` enums in the device headers.
4. Look for new files without a license text.

## Updating NimBLE-Arduino

`libraries/NimBLE-Arduino` is a patched copy of release 2.6.0. `libraries/NimBLE-Arduino/AMBIQ.md` lists every removed, added and patched file; the patches carry `Ambiq:` comments. To update, copy the new release, convert it to LF, remove and patch the same files, and check the settings in `cores/ambiq/ext_nimble_config.h` against the new `syscfg.h`.

**TODO: track upstream with Renovate** (datasource `github-releases`, package `h2zero/NimBLE-Arduino`, version in `library.properties`), with the same caveat as above: a CI job has to apply the copy and the patches.

The BLE controller cannot run in the emulator. `platform-ambiq/examples/ble_peripheral` is checked on the board with its `ble_check.py` (bleak on Windows, pairs with the PIN through WinRT).
