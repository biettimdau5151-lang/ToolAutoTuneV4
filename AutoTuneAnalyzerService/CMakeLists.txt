cmake_minimum_required(VERSION 3.20)
project(AutoTuneAnalyzerService LANGUAGES CXX)

set(CMAKE_CXX_STANDARD 20)
set(CMAKE_CXX_STANDARD_REQUIRED ON)
set(CMAKE_CXX_EXTENSIONS OFF)

add_executable(AutoTuneAnalyzerService
    src/main.cpp
)

if (MSVC)
    target_compile_options(AutoTuneAnalyzerService PRIVATE /W4 /O2)
else()
    target_compile_options(AutoTuneAnalyzerService PRIVATE -Wall -Wextra -O3)
endif()
