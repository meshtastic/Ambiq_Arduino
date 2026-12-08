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
- Run `test/renode/run.py` with `selftest`, `hello` and `deepsleep` after every change to the core. A fix starts with a test that fails.

## Easy to break

- **Linking:** the builder links the core as objects, not as a library. From a library the linker drops files that only replace a weak or libc function, without a message. Functions that only libc calls also need `__attribute__((used))`.
- **Sleep:** only through `am_hal_sysctrl_sleep()`, which has the workaround for erratum ERR028, and with PRIMASK set and BASEPRI at 0.
- **System timer on Apollo3:** it can skip a compare (ERR026), and reads may add counts. Keep compare B, and do not read the timer in `millis()` without need. It restarts at every boot, because RAK's bootloader stops it.
- **`s_now` and `s_tick` in `tick.c`:** read them together only with interrupts masked.
- **UART:** its transmit interrupt comes when the FIFO drains to the trigger level, not while it is empty. Fill the FIFO before waiting for it.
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

**TODO: track upstream with a custom Renovate manager once this repo is on GitHub.** `renovate.json` in `platform-nordicnrf54` shows the pattern.

- Match `tskKERNEL_VERSION_NUMBER` in `include/task.h`, with datasource `github-tags` and package `FreeRTOS/FreeRTOS-Kernel`.
- Use the versioning `regex:^V(?<major>\d+)\.(?<minor>\d+)\.(?<patch>\d+)$`. `semver-coerced`, the setting in the Meshtastic firmware, does not fit: it reads the old tag `V202110.00-SMP` as 202110.0.0 and does not treat tags with an uppercase `V` as stable.
- Renovate changes only the version string. A CI job has to copy the files on the Renovate branch, or the pull request claims a version that it does not contain. The hosted Renovate app blocks `postUpgradeTasks` by default.

## Updating the HAL

1. Move the `system/hal_ambiq` submodule to the new commit.
2. Compare the include list in `cores/ambiq/soc/apollo5/am_mcu_apollo.h` with both originals.
3. Compare `irqs_*.h` with the `IRQn` enums in the device headers.
4. Look for new files without a license text.
