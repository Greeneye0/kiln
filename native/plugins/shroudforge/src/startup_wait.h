// SPDX-License-Identifier: MIT
// kiln-shroudforge: what Kiln's progress window (kiln.progress) says while ShroudForge's startup preparation runs. The
// preparation holds the game's start: after a mod or game change its pregame pass takes minutes, and nothing was on screen
// (KR-MYH9: about 3.5 minutes). The window shows after 2 s, so a start that reuses the last pass shows none.
// No Windows code, so the host test (tests/test-startup-wait.sh) builds it on Linux.
#pragma once
#include <cstdint>

namespace ksf::startup_wait {

struct Text {
    const char* title;  // UTF-8
    const char* line;
};

// In the launcher's languages, by Windows' display language (`langid`: GetUserDefaultUILanguage; the primary language is
// its low 10 bits). Every Chinese gets zh-CN and every Portuguese pt-BR, the ones Kiln has; any other language English.
// Kept short so neither title (16 px) nor line (13 px) clips inside the 484 px progress panel (services/progress.cpp).
inline Text text(uint16_t langid) {
    switch (langid & 0x3ff) {
        case 0x07: return {"ShroudForge-Mods werden vorbereitet",
                           "Nach Änderungen kann das ein paar Minuten dauern."};
        case 0x0a: return {"Preparando los mods de ShroudForge",
                           "Puede tardar unos minutos si cambiaron los mods o el juego."};
        case 0x0c: return {"Préparation des mods ShroudForge",
                           "Cela peut prendre quelques minutes après un changement."};
        case 0x10: return {"Preparazione delle mod ShroudForge",
                           "Può richiedere qualche minuto dopo modifiche a mod o gioco."};
        case 0x11: return {"ShroudForge モッドを準備中",
                           "モッドやゲームの変更後は、数分かかることがあります。"};
        case 0x12: return {"ShroudForge 모드를 준비하는 중",
                           "모드나 게임이 바뀌면 몇 분 걸릴 수 있습니다."};
        case 0x15: return {"Przygotowywanie modów ShroudForge",
                           "Po zmianie modów lub gry może to potrwać kilka minut."};
        case 0x16: return {"Preparando os mods do ShroudForge",
                           "Pode levar alguns minutos após mudanças nos mods ou no jogo."};
        case 0x19: return {"Подготовка модов ShroudForge",
                           "После изменений это может занять несколько минут."};
        case 0x04: return {"正在准备 ShroudForge 模组",
                           "更改模组或更新游戏后，可能需要几分钟。"};
        default: return {"Preparing your ShroudForge mods",
                         "This can take a few minutes after mod or game changes."};
    }
}

}  // namespace ksf::startup_wait
