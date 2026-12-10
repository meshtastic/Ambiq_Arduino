// SPDX-License-Identifier: LGPL-2.1-or-later
#pragma once

// RAK11720 on a WisBlock base board (RAK11722). LEDs are active high.
#define PIN_LED1 44
#define PIN_LED2 45
#define LED_BUILTIN PIN_LED1
#define LED_STATE_ON 1

// UART0, USB converter of the RAK11722
#define PIN_SERIAL_TX 39
#define PIN_SERIAL_RX 40

// UART1, on the WisBlock connector
#define PIN_SERIAL1_TX 42
#define PIN_SERIAL1_RX 43

// SX1262 in the module, IO master 1
#define SPI_INTERFACES_COUNT 2
#define PIN_SPI_MISO 9
#define PIN_SPI_SCK 8
#define PIN_SPI_MOSI 10

// SX1262 control. NSS is a plain GPIO, because RadioLib drives it. DIO2 switches the antenna inside the module, but
// RUI3 says it also reaches pad 14, so leave that pad unconfigured. DIO3 powers the TCXO.
#define PIN_LORA_NSS 11
#define PIN_LORA_DIO1 15
#define PIN_LORA_BUSY 16
#define PIN_LORA_RESET 17
#define PIN_LORA_ANT_POWER 18      // HIGH = on as in RUI3. Zephyr drives it low, which costs 9 dB on receive (measured)
#define LORA_TCXO_VOLTAGE 1.7f     // RUI3
#define LORA_TCXO_STARTUP_US 10000 // RUI3

// WisBlock connector, IO master 0. CS is pad 1.
#define PIN_SPI1_MISO 6
#define PIN_SPI1_SCK 5
#define PIN_SPI1_MOSI 7

// WisBlock connector, IO master 2. The base board has pull-ups.
#define WIRE_INTERFACES_COUNT 1
#define PIN_WIRE_SDA 25
#define PIN_WIRE_SCL 27

// AIN0 and AIN1 of the WisBlock connector, each behind 300 kOhm with 1 MOhm to ground. AIN0 is the battery voltage.
#define PIN_A0 13
#define PIN_A1 33
