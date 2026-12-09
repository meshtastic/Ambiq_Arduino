// SPDX-License-Identifier: LGPL-2.1-or-later
//
// IO masters as SPI and I2C controllers. Without the IOM driver of the HAL, which needs 12 KB of RAM and has loops that
// can run forever. The transfers are in the SPI and Wire libraries and use the registers.
//
// An IO master only has power while it is in use. Deep sleep reaches its lowest current only if all of them are off.
#include "../soc.h"
#include "Arduino.h"
#include "am_mcu_apollo.h"

static bool power(unsigned iom, bool on)
{
    // IO masters 0 to 2 share a power domain, and so do 3 to 5. Its status lags behind, so no other task may switch one of
    // them on while the domain is going off.
    uint32_t primask = __get_PRIMASK();
    __disable_irq();
    am_hal_pwrctrl_periph_e periph = AM_HAL_PWRCTRL_PERIPH_IOM0 + iom;
    uint32_t err = on ? am_hal_pwrctrl_periph_enable(periph) : am_hal_pwrctrl_periph_disable(periph);
    __set_PRIMASK(primask);
    return !err;
}

// Powers it up in a known state. Registers and FIFOs keep their contents if another one kept the power domain on.
static IOM0_Type *open(unsigned iom, uint32_t clock, uint32_t hz)
{
    if (!power(iom, true))
        return NULL;
    IOM0_Type *regs = IOMn(iom);
    regs->SUBMODCTRL = 0;
    regs->INTEN = 0;
    regs->DMACFG = 0;
    regs->DCX = 0;
    regs->CLKCFG = clock;
    // The FIFO reset needs six clocks, and the clock only runs when it is forced on
    regs->FIFOCTRL = 0;
    regs->IOMDBG = IOM0_IOMDBG_IOCLKON_Msk;
    delayMicroseconds(6000000 / hz + 2);
    regs->IOMDBG = 0;
    regs->FIFOCTRL = IOM0_FIFOCTRL_FIFORSTN_Msk;
    return regs;
}

// Enables SPI or I2C and waits until it is ready for a command. If that takes too long, an old command hangs in it.
static bool enable(unsigned iom, uint32_t submodule)
{
    IOM0_Type *regs = IOMn(iom);
    regs->SUBMODCTRL = submodule;
    for (int i = 0; i < 1000; i++) {
        if ((regs->STATUS & (IOM0_STATUS_IDLEST_Msk | IOM0_STATUS_CMDACT_Msk)) == IOM0_STATUS_IDLEST_Msk)
            return true;
        delayMicroseconds(1);
    }
    regs->SUBMODCTRL = 0;
    power(iom, false);
    return false;
}

static const struct {
    uint8_t miso, sck, mosi, func;
} s_spi[] = {{6, 5, 7, 1}, {9, 8, 10, 1}, {25, 27, 28, 5}, {43, 42, 38, 5}, {40, 39, 44, 5}, {49, 48, 47, 5}};

int soc_spi_find(unsigned misoPin, unsigned sckPin, unsigned mosiPin)
{
    for (unsigned i = 0; i < 6; i++)
        if (s_spi[i].miso == misoPin && s_spi[i].sck == sckPin && s_spi[i].mosi == mosiPin)
            return i;
    return -1;
}

static uint32_t spi_clock(uint32_t hz)
{
    // 48, 24, 16, 12, 8, 6, 4 ... 0.5 MHz, all with a duty cycle of 50 %
    for (uint32_t fsel = 1; fsel <= 7; fsel++) {
        if (48000000u >> (fsel - 1) <= hz)
            return _VAL2FLD(IOM0_CLKCFG_FSEL, fsel) | IOM0_CLKCFG_IOCLKEN_Msk;
        if (fsel > 1 && 16000000u >> (fsel - 2) <= hz)
            return _VAL2FLD(IOM0_CLKCFG_FSEL, fsel - 1) | IOM0_CLKCFG_DIV3_Msk | IOM0_CLKCFG_IOCLKEN_Msk;
    }
    uint32_t div = (750000 + hz - 1) / hz;
    return _VAL2FLD(IOM0_CLKCFG_FSEL, 7) | IOM0_CLKCFG_DIVEN_Msk | _VAL2FLD(IOM0_CLKCFG_TOTPER, div - 1) |
           _VAL2FLD(IOM0_CLKCFG_LOWPER, (div - 1) / 2) | IOM0_CLKCFG_IOCLKEN_Msk;
}

void soc_spi_idle(unsigned iom, unsigned mode)
{
    digitalWrite(s_spi[iom].sck, mode & 2 ? HIGH : LOW);
    digitalWrite(s_spi[iom].mosi, LOW);
    pinMode(s_spi[iom].sck, OUTPUT);
    pinMode(s_spi[iom].mosi, OUTPUT);
    am_hal_gpio_pinconfig(s_spi[iom].miso, g_AM_HAL_GPIO_DISABLE); // floats while no device is selected
}

bool soc_spi_open(unsigned iom, uint32_t hz, unsigned mode, bool lsbFirst)
{
    if (hz < 2930)
        hz = 2930; // the limit of spi_clock()
    IOM0_Type *regs = open(iom, spi_clock(hz), hz);
    if (!regs)
        return false;
    uint32_t cfg = IOM0_MSPICFG_FULLDUP_Msk;
    if (lsbFirst)
        cfg |= IOM0_MSPICFG_SPILSB_Msk;
    if (mode & 2)
        cfg |= IOM0_MSPICFG_SPOL_Msk;
    // Polarity and phase must not change in the same write
    regs->MSPICFG = cfg | (regs->MSPICFG & IOM0_MSPICFG_SPHA_Msk);
    regs->MSPICFG = mode & 1 ? cfg | IOM0_MSPICFG_SPHA_Msk : cfg;
    if (!enable(iom, IOM0_SUBMODCTRL_SMOD0EN_Msk))
        return false;

    // Not more than 4 mA, see erratum ERR021
    am_hal_gpio_pincfg_t pin = {.uFuncSel = s_spi[iom].func, .eDriveStrength = AM_HAL_GPIO_PIN_DRIVESTRENGTH_4MA};
    am_hal_gpio_pinconfig(s_spi[iom].sck, pin);
    am_hal_gpio_pinconfig(s_spi[iom].mosi, pin);
    am_hal_gpio_pinconfig(s_spi[iom].miso, pin);
    return true;
}

void soc_spi_close(unsigned iom, unsigned mode)
{
    soc_spi_idle(iom, mode);
    IOMn(iom)->SUBMODCTRL = 0;
    power(iom, false);
}

static const struct {
    uint8_t sda, scl, func;
} s_i2c[] = {{6, 5, 0}, {9, 8, 0}, {25, 27, 4}, {43, 42, 4}, {40, 39, 4}, {49, 48, 4}};

int soc_i2c_find(unsigned sdaPin, unsigned sclPin)
{
    for (unsigned i = 0; i < 6; i++)
        if (s_i2c[i].sda == sdaPin && s_i2c[i].scl == sclPin)
            return i;
    return -1;
}

bool soc_i2c_open(unsigned iom, uint32_t hz)
{
    // Register values from the table in the datasheet, the IO master has no other speeds below 1 MHz
    bool fast = hz >= 400000;
    IOM0_Type *regs = open(iom, fast ? 0x1D0E1201 : 0x773B1201, fast ? 400000 : 100000);
    if (!regs)
        return false;
    regs->MI2CCFG = fast ? 0x0003F270 : 0x0003F070;
    if (!enable(iom, IOM0_SUBMODCTRL_SMOD1EN_Msk))
        return false;

    // A pad is a GPIO for a moment when its function changes. With the outputs at high it does not pull the line low.
    digitalWrite(s_i2c[iom].scl, HIGH);
    digitalWrite(s_i2c[iom].sda, HIGH);
    am_hal_gpio_pincfg_t pin = {.uFuncSel = s_i2c[iom].func,
                                .eDriveStrength = AM_HAL_GPIO_PIN_DRIVESTRENGTH_4MA,
                                .eGPOutcfg = AM_HAL_GPIO_PIN_OUTCFG_OPENDRAIN,
                                .ePullup = AM_HAL_GPIO_PIN_PULLUP_24K};
    am_hal_gpio_pinconfig(s_i2c[iom].scl, pin);
    am_hal_gpio_pinconfig(s_i2c[iom].sda, pin);
    return true;
}

void soc_i2c_close(unsigned iom)
{
    // After a timeout the command still waits for SCL. Without the pins SCL looks free, and it would go on.
    if (IOMn(iom)->STATUS & IOM0_STATUS_CMDACT_Msk)
        IOMn(iom)->SUBMODCTRL = 0;
    // SCL first: if both lines are low, this makes a stop condition
    am_hal_gpio_pinconfig(s_i2c[iom].scl, g_AM_HAL_GPIO_DISABLE);
    delayMicroseconds(5);
    am_hal_gpio_pinconfig(s_i2c[iom].sda, g_AM_HAL_GPIO_DISABLE);
    IOMn(iom)->SUBMODCTRL = 0;
    power(iom, false);
}
