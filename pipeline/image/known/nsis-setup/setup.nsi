; SPDX-License-Identifier: MIT
Unicode true
!include MUI2.nsh
!include LogicLib.nsh
Name "known step"
OutFile "${OUT}"
InstallDir "$LOCALAPPDATA\known-step"
RequestExecutionLevel user
SetCompressor /SOLID lzma
SetDateSave off
!insertmacro MUI_PAGE_DIRECTORY
!insertmacro MUI_PAGE_INSTFILES
!insertmacro MUI_LANGUAGE "English"
!insertmacro MUI_LANGUAGE "German"
Section
  SetOutPath $INSTDIR
  File setup.nsi
  System::Call 'kernel32::GetTickCount()i.r0'
  ${If} $0 = 0
    DetailPrint "$0"
  ${EndIf}
SectionEnd
