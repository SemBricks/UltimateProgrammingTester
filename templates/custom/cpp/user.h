// Interface between the harness (harness.cpp) and your code (user.cpp). Do not edit.
#ifndef UPT_USER_H
#define UPT_USER_H

#include <cstdint>

// Your function: see user.cpp. extern "C" keeps its name plain ("work") in the machine-code view.
extern "C" std::int64_t work(std::int64_t n, int thread, int threads);

#endif
