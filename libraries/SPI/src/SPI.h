// SPDX-License-Identifier: LGPL-2.1-or-later
#pragma once

#include <Arduino.h>

#define SPI_HAS_TRANSACTION 1

#define SPI_MODE0 0
#define SPI_MODE1 1
#define SPI_MODE2 2
#define SPI_MODE3 3

struct SPISettings {
    constexpr SPISettings(uint32_t clock = 4000000, BitOrder order = MSBFIRST, uint8_t mode = SPI_MODE0)
        : clock(clock), order(order), mode(mode)
    {
    }
    uint32_t clock;
    BitOrder order;
    uint8_t mode;
};

// The IO master has power from beginTransaction() to endTransaction(). Open the transaction before CS goes low and close
// it after CS is high again.
//
// Transfers poll, so they also work in interrupts. There is no lock: tasks that share a bus need their own.
class SPIClass
{
  public:
    constexpr SPIClass(uint8_t misoPin, uint8_t sckPin, uint8_t mosiPin) : _miso(misoPin), _sck(sckPin), _mosi(mosiPin) {}

    // Takes effect at the next begin(). The three pins must belong to the same IO master.
    void setPins(uint8_t misoPin, uint8_t sckPin, uint8_t mosiPin);
    void begin();
    void end();

    // The clock is the next slower one of 48, 24, 16, 12, 8, 6, 4 MHz and so on
    void beginTransaction(SPISettings settings);
    void endTransaction();

    uint8_t transfer(uint8_t data);
    uint16_t transfer16(uint16_t data);
    void transfer(void *buffer, size_t count) { transfer(buffer, buffer, count); }
    // Sends 0xFF without tx, and drops the answer without rx. Returns 0xFF in rx if the hardware fails.
    void transfer(const void *tx, void *rx, size_t count);

    void usingInterrupt(int) {}
    void notUsingInterrupt(int) {}
    void attachInterrupt() {}
    void detachInterrupt() {}

  private:
    bool open();
    void close();

    uint8_t _miso, _sck, _mosi;
    int8_t _iom = -1; // -1 before begin()
    bool _open = false;
    SPISettings _settings;
};

#if SPI_INTERFACES_COUNT > 0
extern SPIClass SPI;
#endif
#if SPI_INTERFACES_COUNT > 1
extern SPIClass SPI1;
#endif
