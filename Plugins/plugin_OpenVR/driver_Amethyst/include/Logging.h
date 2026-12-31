#pragma once

#include <cstdarg>
#include <cstdio>
#include <string>

#include <openvr_driver.h>

#ifdef _WIN32
#ifndef WIN32_LEAN_AND_MEAN
#define WIN32_LEAN_AND_MEAN
#endif
#ifndef NOMINMAX
#define NOMINMAX
#endif
#include <Windows.h>
#endif

inline void debug_out(const char* text)
{
    if (text == nullptr) return;
#ifdef _WIN32
    OutputDebugStringA(text);
    OutputDebugStringA("\n");
#else
    std::fputs(text, stderr);
    std::fputc('\n', stderr);
    std::fflush(stderr);
#endif
}

inline void logMessage(const char* fmt, ...)
{
    if (fmt == nullptr) return;
    va_list args;
    char buffer[2048];

    va_start(args, fmt);
    std::vsnprintf(buffer, sizeof(buffer), fmt, args);
    va_end(args);

    if (vr::VRDriverContext() && vr::VRDriverLog())
    {
        vr::VRDriverLog()->Log(buffer);
    }
    else
    {
        debug_out(buffer);
    }
}

inline void logMessage(const std::string& message)
{
    logMessage("%s", message.c_str());
}

inline void logMessageVerbose(const char* fmt, ...)
{
    if (fmt == nullptr) return;
    va_list args;
    char buffer[2048];

    va_start(args, fmt);
    std::vsnprintf(buffer, sizeof(buffer), fmt, args);
    va_end(args);

    debug_out(buffer);
}
