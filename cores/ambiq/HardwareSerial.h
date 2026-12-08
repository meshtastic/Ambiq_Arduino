// SPDX-License-Identifier: LGPL-2.1-or-later
#pragma once

#include "Stream.h"
#include "variant.h"

// Size of each receive and transmit buffer. One byte stays unused.
#ifndef SERIAL_BUFFER_SIZE
#define SERIAL_BUFFER_SIZE 256
#endif

// Bits of the UART line control register, the same on all parts
#define SERIAL_8N1 0x60
#define SERIAL_8N2 0x68
#define SERIAL_8E1 0x66
#define SERIAL_8E2 0x6E
#define SERIAL_8O1 0x62
#define SERIAL_8O2 0x6A

class HardwareSerial : public Stream
{
  public:
    constexpr HardwareSerial(uint8_t port, uint8_t rxPin, uint8_t txPin) : _port(port), _rxPin(rxPin), _txPin(txPin) {}

    // Takes effect at the next begin()
    void setPins(uint8_t rxPin, uint8_t txPin);

    // The port stays closed if the baud rate or a pin is not possible. An open port is restarted.
    void begin(unsigned long baud, uint16_t format = SERIAL_8N1);
    // Sends what is left and powers the port down. Needed for the lowest sleep current.
    void end();
    operator bool() { return _open; }

    int available() override;
    int peek() override;
    int read() override;

    // Waits while the buffer is full. Also works in interrupts and before the scheduler runs, by polling.
    size_t write(uint8_t c) override { return write(&c, 1); }
    size_t write(const uint8_t *buffer, size_t size) override;
    using Print::write;
    int availableForWrite() override;
    // Waits until the last stop bit is out
    void flush() override;

    void irqHandler();

  private:
    bool pump();
    void shutDown();

    uint8_t _port, _rxPin, _txPin;
    // The pins in use, setPins() does not change them
    uint8_t _openRxPin = 0, _openTxPin = 0;
    volatile bool _open = false;
    uint16_t _rxHead = 0, _rxTail = 0, _txHead = 0, _txTail = 0;
};

extern HardwareSerial Serial;
#ifdef PIN_SERIAL1_TX
extern HardwareSerial Serial1;
#endif
