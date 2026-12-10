// SPDX-License-Identifier: LGPL-2.1-or-later
#include "../soc.h"
#include "Arduino.h"
#include "am_mcu_apollo.h"

void soc_init(void)
{
    // Not implemented yet: low power init, SIMO buck, caches
}

void soc_sleep(void)
{
    // Not implemented yet: deep sleep
    am_hal_sysctrl_sleep(AM_HAL_SYSCTRL_SLEEP_NORMAL);
}

void soc_power_off(uint32_t ms)
{
    (void)ms; // Not implemented yet: restarts at once instead of sleeping
    NVIC_SystemReset();
}

void pinMode(uint32_t pin, uint32_t mode)
{
    am_hal_gpio_pincfg_t cfg = mode == OUTPUT ? am_hal_gpio_pincfg_output_with_read : am_hal_gpio_pincfg_input;
    if (mode == INPUT_PULLUP)
        cfg.GP.cfg_b.ePullup = AM_HAL_GPIO_PIN_PULLUP_100K;
    else if (mode == INPUT_PULLDOWN)
        cfg.GP.cfg_b.ePullup = AM_HAL_GPIO_PIN_PULLDOWN_50K;
    am_hal_gpio_pinconfig(pin, cfg);
}

volatile uint32_t *(portOutputRegister)(uint32_t port)
{
    return &GPIO->WT0 + port;
}

volatile uint32_t *(portInputRegister)(uint32_t port)
{
    return &GPIO->RD0 + port;
}

// Not implemented yet: the rest of this file. Until then attachInterrupt(), analogRead(), SPI and Wire fail, and the
// linker script has no file system area.
bool soc_pin_irq_enable(unsigned pin, unsigned mode)
{
    return false;
}

void soc_pin_irq_disable(unsigned pin) {}

int soc_adc_channel(unsigned pin)
{
    return -1;
}

unsigned soc_adc_noise_channel(void)
{
    return 0;
}

bool soc_adc_read(unsigned channel, unsigned reference, uint16_t *samples, unsigned count)
{
    return false;
}

void soc_chip_id(uint32_t id[2])
{
    id[0] = MCUCTRL->CHIPID0;
    id[1] = MCUCTRL->CHIPID1;
}

int soc_spi_find(unsigned misoPin, unsigned sckPin, unsigned mosiPin)
{
    return -1;
}

void soc_spi_idle(unsigned iom, unsigned mode) {}

bool soc_spi_open(unsigned iom, uint32_t hz, unsigned mode, bool lsbFirst)
{
    return false;
}

void soc_spi_close(unsigned iom, unsigned mode) {}

int soc_i2c_find(unsigned sdaPin, unsigned sclPin)
{
    return -1;
}

bool soc_i2c_open(unsigned iom, uint32_t hz)
{
    return false;
}

void soc_i2c_close(unsigned iom) {}

void delayMicroseconds(uint32_t us)
{
    am_hal_delay_us(us);
}

bool soc_uart_open(unsigned port, uint32_t baud, uint32_t format, unsigned rxPin, unsigned txPin)
{
    return false;
}

void soc_uart_close(unsigned port, unsigned rxPin, unsigned txPin) {}

void soc_enter_bootloader(void) {}
