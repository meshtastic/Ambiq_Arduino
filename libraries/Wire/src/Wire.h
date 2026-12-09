// SPDX-License-Identifier: LGPL-2.1-or-later
#pragma once

#include <Arduino.h>

#define WIRE_HAS_END 1

// Longest transfer. Adafruit libraries look for this name.
#define I2C_BUFFER_LENGTH 256

// I2C master. The IO master and the pins are only on during a transfer.
//
// Transfers poll. One task at a time: the received bytes are read after requestFrom() returns, so a lock in here would not
// help.
class TwoWire : public Stream
{
  public:
    constexpr TwoWire(uint8_t sdaPin, uint8_t sclPin) : _sda(sdaPin), _scl(sclPin) {}

    // Takes effect at the next begin(). Both pins must belong to the same IO master.
    void setPins(uint8_t sdaPin, uint8_t sclPin);
    void begin();
    void end();
    void setClock(uint32_t hz); // 400 kHz from 400000, 100 kHz below

    void beginTransmission(uint8_t address);
    // Without data it tests if a device answers. stop = false keeps the bus for requestFrom().
    // 0 ok, 1 too much data, 2 no answer to the address or to data, 4 other error, 5 bus blocked or timeout
    uint8_t endTransmission(bool stop = true);
    // Returns the number of bytes, 0 after an error
    size_t requestFrom(uint8_t address, size_t count, bool stop = true);

    size_t write(uint8_t data) override;
    size_t write(const uint8_t *data, size_t count) override;
    using Print::write;

    int available() override;
    int read() override;
    int peek() override;
    void flush() override {}

  private:
    uint8_t transfer(uint8_t address, bool read, size_t count, bool stop);
    uint8_t run(uint8_t address, bool read, size_t count, bool stop);
    void release();

    uint8_t _sda, _scl;
    int8_t _iom = -1;   // -1 before begin()
    bool _held = false; // after endTransmission(false)
    bool _overflow = false;
    uint8_t _address = 0;
    uint16_t _txCount = 0, _rxCount = 0, _rxPos = 0;
    uint32_t _hz = 100000;
};

#if WIRE_INTERFACES_COUNT > 0
extern TwoWire Wire;
#endif
