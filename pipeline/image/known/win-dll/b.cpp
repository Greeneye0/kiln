// SPDX-License-Identifier: MIT
#include <regex>
#include <sstream>
#include <stdexcept>
#include <string>
#include <vector>

std::string words(const std::vector<int>& v) {
    std::ostringstream s;
    for (int x : v) s << x << ',';
    std::string t = s.str();
    if (!std::regex_match(t, std::regex("([0-9]+,)*"))) throw std::runtime_error(t);
    return t;
}
