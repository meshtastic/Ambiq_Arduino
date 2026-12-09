// SPDX-License-Identifier: LGPL-2.1-or-later
#include "Adafruit_LittleFS.h"

using Adafruit_LittleFS_Namespace::File;

// Each public function holds the lock from its first to its last step. It is recursive, so they can call each other.
namespace
{
struct Lock {
    Adafruit_LittleFS &fs;
    Lock(Adafruit_LittleFS &f) : fs(f) { fs._lockFS(); }
    ~Lock() { fs._unlockFS(); }
};
} // namespace

void Adafruit_LittleFS::_lockFS()
{
    if (xTaskGetSchedulerState() != taskSCHEDULER_NOT_STARTED)
        xSemaphoreTakeRecursive(_mutex, portMAX_DELAY);
}

void Adafruit_LittleFS::_unlockFS()
{
    if (xTaskGetSchedulerState() != taskSCHEDULER_NOT_STARTED)
        xSemaphoreGiveRecursive(_mutex);
}

bool Adafruit_LittleFS::begin()
{
    Lock lock(*this);
    if (!_mounted)
        _mounted = lfs_mount(&_lfs, _config) == 0;
    return _mounted;
}

void Adafruit_LittleFS::end()
{
    Lock lock(*this);
    if (_mounted)
        lfs_unmount(&_lfs);
    _mounted = false;
}

bool Adafruit_LittleFS::format()
{
    Lock lock(*this);
    bool mounted = _mounted;
    end();
    return lfs_format(&_lfs, _config) == 0 && (!mounted || begin());
}

bool Adafruit_LittleFS::exists(const char *path)
{
    Lock lock(*this);
    struct lfs_info info;
    return _mounted && lfs_stat(&_lfs, path, &info) == 0;
}

bool Adafruit_LittleFS::mkdir(const char *path)
{
    Lock lock(*this);
    char *partial = _mounted ? strdup(path) : nullptr;
    if (!partial)
        return false;
    int err = 0;
    for (char *slash = strchr(partial, '/'); slash && (!err || err == LFS_ERR_EXIST); slash = strchr(slash + 1, '/')) {
        if (slash == partial)
            continue;
        *slash = 0;
        err = lfs_mkdir(&_lfs, partial);
        *slash = '/';
    }
    free(partial);
    if (!err || err == LFS_ERR_EXIST)
        err = lfs_mkdir(&_lfs, path);
    return !err || err == LFS_ERR_EXIST;
}

bool Adafruit_LittleFS::remove(const char *path)
{
    Lock lock(*this);
    return _mounted && lfs_remove(&_lfs, path) == 0;
}

bool Adafruit_LittleFS::rename(const char *from, const char *to)
{
    Lock lock(*this);
    return _mounted && lfs_rename(&_lfs, from, to) == 0;
}

bool Adafruit_LittleFS::rmdir_r(const char *path)
{
    Lock lock(*this);
    File dir = open(path);
    bool ok = dir.isDirectory();
    while (File entry = ok ? dir.openNextFile() : File(*this)) {
        bool isDir = entry.isDirectory();
        char child[strlen(path) + strlen(entry.name()) + 2];
        sprintf(child, "%s/%s", path, entry.name());
        entry.close();
        ok = isDir ? rmdir_r(child) : remove(child);
    }
    dir.close();
    return ok && remove(path);
}

size_t Adafruit_LittleFS::usedBytes()
{
    Lock lock(*this);
    lfs_ssize_t blocks = _mounted ? lfs_fs_size(&_lfs) : 0;
    return blocks < 0 ? totalBytes() : blocks * _config->block_size;
}

bool File::open(const char *path, uint8_t mode)
{
    Lock lock(*_fs);
    close();
    if (!_fs->_isMounted())
        return false;

    struct lfs_info info;
    int err = lfs_stat(_fs->_getFS(), path, &info);
    if (!err && info.type == LFS_TYPE_DIR) {
        _dir = (Dir *)malloc(sizeof(Dir) + strlen(path) + 1);
        if (!_dir)
            return false;
        strcpy(_dir->path, path);
        if (lfs_dir_open(_fs->_getFS(), &_dir->dir, path)) {
            free(_dir);
            _dir = nullptr;
        }
    } else if (!err || (err == LFS_ERR_NOENT && mode == FILE_O_WRITE)) {
        _file = (lfs_file_t *)malloc(sizeof(lfs_file_t));
        if (!_file)
            return false;
        if (lfs_file_open(_fs->_getFS(), _file, path, mode == FILE_O_WRITE ? LFS_O_RDWR | LFS_O_CREAT : LFS_O_RDONLY)) {
            free(_file);
            _file = nullptr;
        } else if (mode == FILE_O_WRITE) {
            lfs_file_seek(_fs->_getFS(), _file, 0, LFS_SEEK_END);
        }
    }
    if (!isOpen())
        return false;
    const char *slash = strrchr(path, '/');
    strlcpy(_name, slash ? slash + 1 : path, sizeof(_name));
    return true;
}

void File::close()
{
    Lock lock(*_fs);
    if (_file)
        lfs_file_close(_fs->_getFS(), _file);
    if (_dir)
        lfs_dir_close(_fs->_getFS(), &_dir->dir);
    free(_file);
    free(_dir);
    _file = nullptr;
    _dir = nullptr;
}

size_t File::write(const uint8_t *buffer, size_t size)
{
    Lock lock(*_fs);
    if (!_file || !(_file->flags & LFS_O_WRONLY)) // littlefs has an assert for it
        return 0;
    lfs_ssize_t written = lfs_file_write(_fs->_getFS(), _file, buffer, size);
    return written < 0 ? 0 : written;
}

int File::read(void *buffer, uint16_t size)
{
    Lock lock(*_fs);
    return _file ? lfs_file_read(_fs->_getFS(), _file, buffer, size) : 0;
}

int File::read()
{
    uint8_t c;
    return read(&c, 1) == 1 ? c : -1;
}

int File::peek()
{
    Lock lock(*_fs);
    uint32_t pos = position();
    int c = read();
    seek(pos);
    return c;
}

int File::available()
{
    Lock lock(*_fs);
    return size() - position();
}

void File::flush()
{
    Lock lock(*_fs);
    if (_file)
        lfs_file_sync(_fs->_getFS(), _file);
}

bool File::seek(uint32_t pos)
{
    Lock lock(*_fs);
    return _file && lfs_file_seek(_fs->_getFS(), _file, pos, LFS_SEEK_SET) >= 0;
}

uint32_t File::position()
{
    Lock lock(*_fs);
    return _file ? lfs_file_tell(_fs->_getFS(), _file) : 0;
}

uint32_t File::size()
{
    Lock lock(*_fs);
    return _file ? lfs_file_size(_fs->_getFS(), _file) : 0;
}

bool File::truncate(uint32_t size)
{
    Lock lock(*_fs);
    return _file && (_file->flags & LFS_O_WRONLY) && lfs_file_truncate(_fs->_getFS(), _file, size) == 0;
}

bool File::truncate()
{
    Lock lock(*_fs);
    return truncate(position());
}

void File::rewindDirectory()
{
    Lock lock(*_fs);
    if (_dir)
        lfs_dir_rewind(_fs->_getFS(), &_dir->dir);
}

File File::openNextFile(uint8_t mode)
{
    Lock lock(*_fs);
    File next(*_fs);
    struct lfs_info info;
    while (_dir && lfs_dir_read(_fs->_getFS(), &_dir->dir, &info) > 0) {
        if (!strcmp(info.name, ".") || !strcmp(info.name, ".."))
            continue;
        char path[strlen(_dir->path) + strlen(info.name) + 2];
        sprintf(path, "%s/%s", _dir->path, info.name);
        next.open(path, mode);
        break;
    }
    return next;
}
