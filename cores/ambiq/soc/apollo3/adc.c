// SPDX-License-Identifier: LGPL-2.1-or-later
#include "../soc.h"
#include "Arduino.h"
#include "am_mcu_apollo.h"

// The index is the channel. All of them have function 0 for the ADC.
static const uint8_t s_pads[] = {16, 29, 11, 31, 32, 33, 34, 35, 13, 12};

int soc_adc_channel(unsigned pin)
{
    for (unsigned i = 0; i < sizeof(s_pads); i++)
        if (s_pads[i] == pin) {
            am_hal_gpio_pinconfig(pin, (am_hal_gpio_pincfg_t){0});
            return i;
        }
    return -1;
}

unsigned soc_adc_noise_channel(void)
{
    return ADC_SL0CFG_CHSEL0_TEMP; // in the middle of the range at 1.5 V
}

static int convert(void)
{
    ADC->SWT = ADC_SWT_SWT_GEN_SW_TRIGGER;
    for (int i = 0; i < 100000; i++)
        if (ADC->FIFO & ADC_FIFO_COUNT_Msk)
            return AM_HAL_ADC_FIFO_SAMPLE(ADC->FIFOPR);
    return -1;
}

bool soc_adc_read(unsigned channel, unsigned reference, uint16_t *samples, unsigned count)
{
    if (am_hal_pwrctrl_periph_enable(AM_HAL_PWRCTRL_PERIPH_ADC))
        return false;
    // Half the clock for twice the sample time, 0.2 us. All settings have to be there before ADCEN.
    uint32_t cfg = _VAL2FLD(ADC_CFG_CLKSEL, ADC_CFG_CLKSEL_HFRC_DIV2) | _VAL2FLD(ADC_CFG_TRIGSEL, ADC_CFG_TRIGSEL_SWT) |
                   _VAL2FLD(ADC_CFG_REFSEL, reference == AR_INTERNAL_1_5 ? ADC_CFG_REFSEL_INT1P5 : ADC_CFG_REFSEL_INT2P0) |
                   _VAL2FLD(ADC_CFG_CKMODE, ADC_CFG_CKMODE_LLCKMODE) | ADC_CFG_DFIFORDEN_Msk;
    ADC->CFG = cfg;
    ADC->SL0CFG = _VAL2FLD(ADC_SL0CFG_CHSEL0, channel) | ADC_SL0CFG_SLEN0_Msk; // 14 bits, no averaging
    ADC->CFG = cfg | ADC_CFG_ADCEN_Msk;

    // The first conversion takes 0.8 ms, for the reference and a calibration
    bool ok = true;
    for (unsigned i = 0; i < count && ok; i++) {
        int value = convert();
        ok = value >= 0;
        samples[i] = value;
    }

    ADC->CFG = cfg;
    am_hal_pwrctrl_periph_disable(AM_HAL_PWRCTRL_PERIPH_ADC);
    return ok;
}
