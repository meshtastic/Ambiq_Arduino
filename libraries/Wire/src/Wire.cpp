// SPDX-License-Identifier: LGPL-2.1-or-later
//
// Data goes through the IO master. A transfer without data, which scanners use, is done with the pins: if a device
// stretches the clock, the IO master can report an answer for every address. The same code frees a blocked bus.
#include "Wire.h"
#include "am_mcu_apollo.h"
#include "soc/soc.h"

#if WIRE_INTERFACES_COUNT > 1
#error "The buffers below are for one bus"
#endif
#if WIRE_INTERFACES_COUNT > 0
TwoWire Wire(PIN_WIRE_SDA, PIN_WIRE_SCL);
#endif

static uint8_t s_tx[I2C_BUFFER_LENGTH], s_rx[I2C_BUFFER_LENGTH];

#define STRETCH_US 200000 // SCD30 holds the clock for up to 150 ms
#define IDLE_STATUS(iom) (((iom)->STATUS & (IOM0_STATUS_IDLEST_Msk | IOM0_STATUS_CMDACT_Msk)) == IOM0_STATUS_IDLEST_Msk)
#define ERRORS                                                                                                         \
    (IOM0_INTSTAT_ARB_Msk | IOM0_INTSTAT_ICMD_Msk | IOM0_INTSTAT_IACC_Msk | IOM0_INTSTAT_FOVFL_Msk | IOM0_INTSTAT_FUNDFL_Msk)

// Pins as open drain outputs: the output stays at low, and the direction makes the level

static void pullLow(uint8_t pin)
{
    pinMode(pin, OUTPUT);
    delayMicroseconds(5);
}

// Returns false if somebody else holds the line
static bool letRise(uint8_t pin, unsigned us)
{
    pinMode(pin, INPUT_PULLUP);
    for (unsigned waited = 0; !digitalRead(pin); waited += 5) {
        if (waited >= us)
            return false;
        delayMicroseconds(5);
    }
    delayMicroseconds(5);
    return true;
}

static bool stopCondition(uint8_t sda, uint8_t scl)
{
    pullLow(scl);
    pullLow(sda);
    return letRise(scl, STRETCH_US) && letRise(sda, 10);
}

static bool takeBus(uint8_t sda, uint8_t scl)
{
    digitalWrite(sda, LOW); // no effect on the lines, both pins are off
    digitalWrite(scl, LOW);
    if (!letRise(scl, 25000))
        return false;
    if (letRise(sda, 10))
        return true;
    // A device is in the middle of a byte. Clock it on until it sends a 1 or lets go. The start condition that follows ends
    // its transfer. A stop condition would need SCL low once more, and the next bit can be a 0 again.
    for (int i = 0; i < 9 && !digitalRead(sda); i++) {
        pullLow(scl);
        if (!letRise(scl, 25000))
            return false;
    }
    return digitalRead(sda);
}

// Sends the address only
static uint8_t probe(uint8_t sda, uint8_t scl, uint8_t address)
{
    pullLow(sda); // start condition
    uint32_t bits = address << 2 | 1; // address, write, and a high level for the answer
    bool answer = false;
    for (int i = 8; i >= 0; i--) {
        pullLow(scl);
        if (bits >> i & 1)
            letRise(sda, 0);
        else
            pullLow(sda);
        if (!letRise(scl, STRETCH_US))
            return 5;
        answer = !digitalRead(sda);
    }
    if (!stopCondition(sda, scl))
        return 5;
    return answer ? 0 : 2;
}

void TwoWire::setPins(uint8_t sdaPin, uint8_t sclPin)
{
    end();
    _sda = sdaPin;
    _scl = sclPin;
}

void TwoWire::begin()
{
    if (_iom < 0)
        _iom = soc_i2c_find(_sda, _scl);
}

void TwoWire::end()
{
    release();
    _iom = -1;
}

void TwoWire::setClock(uint32_t hz)
{
    _hz = hz;
}

// Ends a transfer that kept the bus
void TwoWire::release()
{
    if (_held)
        soc_i2c_close(_iom);
    _held = false;
}

uint8_t TwoWire::transfer(uint8_t address, bool read, size_t count, bool stop)
{
    if (_iom < 0)
        return 4;
    if (!count)
        release();
    if (!_held) {
        uint8_t error = takeBus(_sda, _scl) ? 0 : 5;
        if (!error && count)
            error = soc_i2c_open(_iom, _hz) ? 0 : 4;
        else if (!error)
            error = probe(_sda, _scl, address);
        if (error || !count) {
            am_hal_gpio_pinconfig(_scl, g_AM_HAL_GPIO_DISABLE);
            am_hal_gpio_pinconfig(_sda, g_AM_HAL_GPIO_DISABLE);
            return error;
        }
    }
    _held = true;
    uint8_t error = run(address, read, count, stop);
    if (error || stop)
        release();
    return error;
}

uint8_t TwoWire::run(uint8_t address, bool read, size_t count, bool stop)
{
    IOM0_Type *iom = IOMn(_iom);
    size_t pos = 0;
    auto fill = [&] {
        for (; pos < count && _FLD2VAL(IOM0_FIFOPTR_FIFO0REM, iom->FIFOPTR) >= 4; pos += 4) {
            uint32_t word = 0;
            memcpy(&word, s_tx + pos, min(count - pos, (size_t)4));
            iom->FIFOPUSH = word;
        }
    };

    iom->INTCLR = 0xFFFFFFFF;
    iom->DEVCFG = address;
    if (!read)
        fill(); // before the command, which needs data
    iom->CMD = _VAL2FLD(IOM0_CMD_CMD, read ? IOM0_CMD_CMD_READ : IOM0_CMD_CMD_WRITE) | _VAL2FLD(IOM0_CMD_TSIZE, count) |
               (stop ? 0 : IOM0_CMD_CONT_Msk);

    for (unsigned waited = 0; waited < STRETCH_US; waited += 10) {
        // The status still looks idle right after the command, so wait for the end of it as well
        bool idle = IDLE_STATUS(iom);
        uint32_t ints = iom->INTSTAT;
        bool over = idle && (ints & (IOM0_INTSTAT_CMDCMP_Msk | IOM0_INTSTAT_NAK_Msk | ERRORS));

        size_t before = pos;
        if (read) {
            // Whole words only. The chip fills up the last one, the HAL reads it the same way.
            while (pos < count && _FLD2VAL(IOM0_FIFOPTR_FIFO1SIZ, iom->FIFOPTR) >= 4) {
                uint32_t word = iom->FIFOPOP;
                memcpy(s_rx + pos, &word, min(count - pos, (size_t)4));
                pos += 4;
            }
        } else if (!over) {
            fill();
        }
        if (over) {
            if (ints & IOM0_INTSTAT_NAK_Msk)
                return 2;
            if ((ints & ERRORS) || (!read && pos < count))
                return 4;
            if (pos >= count)
                return 0;
            // The last received words can come after the status
        }
        if (pos != before)
            waited = 0;
        delayMicroseconds(10);
    }
    return 5;
}

void TwoWire::beginTransmission(uint8_t address)
{
    _address = address;
    _txCount = 0;
    _overflow = false;
}

uint8_t TwoWire::endTransmission(bool stop)
{
    size_t count = _txCount;
    _txCount = 0;
    return _overflow ? 1 : transfer(_address, false, count, stop);
}

size_t TwoWire::requestFrom(uint8_t address, size_t count, bool stop)
{
    _rxCount = _rxPos = 0;
    count = min(count, sizeof(s_rx));
    if (count && transfer(address, true, count, stop) == 0) // a read without data would never end
        _rxCount = count;
    return _rxCount;
}

size_t TwoWire::write(uint8_t data)
{
    return write(&data, 1);
}

size_t TwoWire::write(const uint8_t *data, size_t count)
{
    if (count > sizeof(s_tx) - _txCount) {
        _overflow = true;
        return 0;
    }
    memcpy(s_tx + _txCount, data, count);
    _txCount += count;
    return count;
}

int TwoWire::available()
{
    return _rxCount - _rxPos;
}

int TwoWire::read()
{
    return _rxPos < _rxCount ? s_rx[_rxPos++] : -1;
}

int TwoWire::peek()
{
    return _rxPos < _rxCount ? s_rx[_rxPos] : -1;
}
