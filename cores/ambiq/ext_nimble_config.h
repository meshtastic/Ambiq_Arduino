// SPDX-License-Identifier: LGPL-2.1-or-later
//
// NimBLE settings of this core. NimBLE-Arduino includes this file on every chip except the ESP32, and keeps the
// default of its syscfg.h for everything not set here.
#pragma once

#include <stdint.h> // the headers of NimBLE-Arduino expect it from here

// The generated defaults in NimBLE-Arduino's syscfg.h, which the nRF5 core replaces with its own lists
#define NIMBLE_SYSCFG_DEFAULTS 1

// The controller is in the chip, outside NimBLE. The host reaches it through the HCI transport in
// libraries/NimBLE-Arduino/src/nimble/nimble/transport/apollo3.
#define NIMBLE_CFG_CONTROLLER 0
#define MYNEWT_VAL_BLE_CONTROLLER (0)
#define MYNEWT_VAL_BLE_TRANSPORT_LL__native (0)
#define MYNEWT_VAL_BLE_TRANSPORT_LL__socket (0)
#define MYNEWT_VAL_BLE_TRANSPORT_LL__apollo3 (1)

// Host settings where the generated defaults (a Mynewt test target) differ from the nRF5 core
#define MYNEWT_VAL_BLE_MESH (0)
#define MYNEWT_VAL_BLE_HS_DEBUG (0)
#define MYNEWT_VAL_BLE_SM_BONDING (1)
#define MYNEWT_VAL_BLE_ATT_SVR_MAX_PREP_ENTRIES (5)
#define MYNEWT_VAL_BLE_GATT_READ_MAX_ATTRS (4)
#define MYNEWT_VAL_BLE_HCI_EVT_HI_BUF_COUNT (2)

// Bonds survive a restart, in the internal file system (ble_store_ambiq.cpp in NimBLE-Arduino)
#define MYNEWT_VAL_BLE_STORE_CONFIG_PERSIST (1)

// Also needed by the C sources, which do not see nimconfig.h. The defaults are its defaults, a project can set them.
#ifndef CONFIG_BT_NIMBLE_MAX_CONNECTIONS
#define CONFIG_BT_NIMBLE_MAX_CONNECTIONS 3
#endif
#define MYNEWT_VAL_BLE_MAX_CONNECTIONS (CONFIG_BT_NIMBLE_MAX_CONNECTIONS)
#ifndef CONFIG_BT_NIMBLE_HOST_TASK_STACK_SIZE
#define CONFIG_BT_NIMBLE_HOST_TASK_STACK_SIZE 4096
#endif
