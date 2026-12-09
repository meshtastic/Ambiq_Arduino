// SPDX-License-Identifier: LGPL-2.1-or-later
#include "SPI.h"
#include "am_mcu_apollo.h"
#include "soc/soc.h"

#if SPI_INTERFACES_COUNT > 0
SPIClass SPI(PIN_SPI_MISO, PIN_SPI_SCK, PIN_SPI_MOSI);
#endif
#if SPI_INTERFACES_COUNT > 1
SPIClass SPI1(PIN_SPI1_MISO, PIN_SPI1_SCK, PIN_SPI1_MOSI);
#endif

#define FIFO_SIZE 32
#define ERRORS (IOM0_INTSTAT_ICMD_Msk | IOM0_INTSTAT_IACC_Msk | IOM0_INTSTAT_FOVFL_Msk | IOM0_INTSTAT_FUNDFL_Msk)

void SPIClass::setPins(uint8_t misoPin, uint8_t sckPin, uint8_t mosiPin)
{
    _miso = misoPin;
    _sck = sckPin;
    _mosi = mosiPin;
}

void SPIClass::begin()
{
    if (_iom >= 0)
        return;
    _iom = soc_spi_find(_miso, _sck, _mosi);
    if (_iom >= 0)
        soc_spi_idle(_iom, _settings.mode);
}

void SPIClass::end()
{
    close();
    _iom = -1;
}

bool SPIClass::open()
{
    if (!_open && _iom >= 0)
        _open = soc_spi_open(_iom, _settings.clock, _settings.mode, _settings.order == LSBFIRST);
    return _open;
}

void SPIClass::close()
{
    if (_open)
        soc_spi_close(_iom, _settings.mode);
    _open = false;
}

void SPIClass::beginTransaction(SPISettings settings)
{
    close();
    if (_iom >= 0 && settings.mode != _settings.mode)
        soc_spi_idle(_iom, settings.mode);
    _settings = settings;
    open();
}

void SPIClass::endTransaction()
{
    close();
}

// Moves up to 32 bytes, which is the size of the FIFOs. Nothing can overflow then, however late the CPU is.
static bool exchange(IOM0_Type *iom, const uint8_t *tx, uint8_t *rx, size_t count)
{
    iom->INTCLR = 0xFFFFFFFF;
    for (size_t i = 0; i < count; i += 4) { // before the command, which needs data
        uint32_t word = 0xFFFFFFFF;
        if (tx)
            memcpy(&word, tx + i, min(count - i, (size_t)4));
        iom->FIFOPUSH = word;
    }
    iom->CMD = _VAL2FLD(IOM0_CMD_CMD, IOM0_CMD_CMD_WRITE) | _VAL2FLD(IOM0_CMD_TSIZE, count);

    // The status and the FIFO lag behind. A short transfer can be over before the status shows that it began, so check
    // the end of the command, the status and the number of received bytes.
    for (uint32_t polls = 0;; polls++) {
        uint32_t ints = iom->INTSTAT;
        if ((ints & ERRORS) || polls == 2000000) // 32 bytes at 3 kHz take 90 ms
            return false;
        if ((ints & IOM0_INTSTAT_CMDCMP_Msk) &&
            (iom->STATUS & (IOM0_STATUS_IDLEST_Msk | IOM0_STATUS_CMDACT_Msk)) == IOM0_STATUS_IDLEST_Msk &&
            _FLD2VAL(IOM0_FIFOPTR_FIFO1SIZ, iom->FIFOPTR) == ((count + 3) & ~3))
            break;
    }

    // All words, also without rx. What stays in the FIFO would shift the next transfer.
    for (size_t i = 0; i < count; i += 4) {
        uint32_t word = iom->FIFOPOP;
        if (rx)
            memcpy(rx + i, &word, min(count - i, (size_t)4));
    }
    return true;
}

void SPIClass::transfer(const void *txBuffer, void *rxBuffer, size_t count)
{
    const uint8_t *tx = (const uint8_t *)txBuffer;
    uint8_t *rx = (uint8_t *)rxBuffer;
    if (!count)
        return;
    bool single = !_open; // a transfer without a transaction
    bool ok = open();

    while (count && ok) {
        size_t n = min(count, (size_t)FIFO_SIZE);
        ok = exchange(IOMn(_iom), tx, rx, n);
        if (!ok)
            break;
        if (tx)
            tx += n;
        if (rx)
            rx += n;
        count -= n;
    }
    if (!ok) {
        if (rx)
            memset(rx, 0xFF, count);
        close(); // the next open() resets the IO master
        if (!single)
            open();
    } else if (single) {
        close();
    }
}

uint8_t SPIClass::transfer(uint8_t data)
{
    transfer(&data, &data, 1);
    return data;
}

uint16_t SPIClass::transfer16(uint16_t data)
{
    if (_settings.order == MSBFIRST)
        data = __builtin_bswap16(data);
    transfer(&data, &data, 2);
    return _settings.order == MSBFIRST ? __builtin_bswap16(data) : data;
}
