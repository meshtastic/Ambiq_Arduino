// SPDX-License-Identifier: LGPL-2.1-or-later
#pragma once

// LittleFS with the class names of the Adafruit nRF cores

#include <Arduino.h>
#include <lfs.h>

class Adafruit_LittleFS;

namespace Adafruit_LittleFS_Namespace
{
// Write creates the file if needed and starts at its end
enum { FILE_O_READ = 0, FILE_O_WRITE = 1 };

// Copies share the open file. It stays open until close(), as in the Adafruit cores.
class File : public Stream
{
  public:
    File(); // for InternalFS
    File(Adafruit_LittleFS &fs) : _fs(&fs) {}
    File(const char *path, uint8_t mode, Adafruit_LittleFS &fs) : _fs(&fs) { open(path, mode); }

    bool open(const char *path, uint8_t mode);
    void close();
    bool isOpen() { return _file || _dir; }
    operator bool() { return isOpen(); }

    size_t write(uint8_t c) override { return write(&c, 1); }
    size_t write(const uint8_t *buffer, size_t size) override;
    using Print::write;
    int read() override;
    int read(void *buffer, uint16_t size);
    int peek() override;
    int available() override;
    void flush() override;

    bool seek(uint32_t pos);
    uint32_t position();
    uint32_t size();
    bool truncate(uint32_t size);
    bool truncate(); // at the position

    const char *name() { return _name; } // without the directory
    bool isDirectory() { return _dir; }
    File openNextFile(uint8_t mode = FILE_O_READ);
    void rewindDirectory();

  private:
    struct Dir {
        lfs_dir_t dir;
        char path[];
    };
    Adafruit_LittleFS *_fs;
    lfs_file_t *_file = nullptr;
    Dir *_dir = nullptr;
    char _name[LFS_NAME_MAX + 1] = "";
};
} // namespace Adafruit_LittleFS_Namespace

// All functions can be used from several tasks
class Adafruit_LittleFS
{
  public:
    Adafruit_LittleFS(const struct lfs_config *config) : _config(config)
    {
        _mutex = xSemaphoreCreateRecursiveMutexStatic(&_mutexBuffer);
    }

    bool begin();
    void end();
    bool format(); // close all files first. Old contents stay in the flash until their pages are used again

    Adafruit_LittleFS_Namespace::File open(const char *path, uint8_t mode = Adafruit_LittleFS_Namespace::FILE_O_READ)
    {
        return Adafruit_LittleFS_Namespace::File(path, mode, *this);
    }
    bool exists(const char *path);
    bool mkdir(const char *path); // with its parents. Each directory takes two pages
    bool remove(const char *path);
    bool rename(const char *from, const char *to); // replaces an existing file, also safe if the power fails
    bool rmdir(const char *path) { return remove(path); }
    bool rmdir_r(const char *path); // with its contents
    size_t totalBytes() { return _mounted ? _config->block_count * _config->block_size : 0; }
    size_t usedBytes();

    // For Meshtastic and File. Keep the lock while you call functions of littlefs directly.
    lfs_t *_getFS() { return &_lfs; }
    void _lockFS();
    void _unlockFS();
    bool _isMounted() { return _mounted; }

  private:
    const struct lfs_config *_config;
    lfs_t _lfs = {};
    bool _mounted = false;
    SemaphoreHandle_t _mutex; // recursive
    StaticSemaphore_t _mutexBuffer;
};
