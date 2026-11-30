#pragma once

static inline int DecodePackageTemperature(unsigned int target, unsigned int status, int *celsius)
{
    const int tjMax = (int)((target >> 16) & 0xff);
    const int delta = (int)((status >> 16) & 0x7f);
    const int temperature = tjMax - delta;
    if (tjMax < 60 || tjMax > 125 || temperature < -40)
        return 0;

    *celsius = temperature;
    return 1;
}
