# SPDX-License-Identifier: MIT
cmake_minimum_required(VERSION 3.25)
project(known CXX RC)
set(CMAKE_CXX_STANDARD 23)
add_library(known SHARED a.cpp b.cpp known.rc)
target_compile_options(known PRIVATE $<$<COMPILE_LANGUAGE:CXX>:/EHsc /utf-8 /W4>)
