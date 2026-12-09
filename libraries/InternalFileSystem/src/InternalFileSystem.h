// SPDX-License-Identifier: LGPL-2.1-or-later
#pragma once

#include "Adafruit_LittleFS.h"

// File system in the internal flash. An erase stops everything else for up to 20 ms, so Serial can lose input above 9600
// baud while a file is written.
class InternalFileSystem : public Adafruit_LittleFS
{
  public:
    InternalFileSystem();
    bool begin(); // formats the area if it has no file system
};

extern InternalFileSystem InternalFS;
