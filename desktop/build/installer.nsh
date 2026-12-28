# electron-builder puts this into its installer script and inserts the macros with these names.
# The installer asks for the language once for each user, with English selected. A silent install or an update never asks.

# The app reads this file (src/language.ts) in its data folder (src/settings.ts). Tests use another folder.
!define /ifndef KS_DATA_FOLDER "$LOCALAPPDATA\KanbanShift Desktop"
!define KS_LANGUAGE_FILE "${KS_DATA_FOLDER}\language.txt"

# Without this a Windows for another code page could hide Vietnamese in the dialog.
!define MUI_LANGDLL_ALLLANGUAGES

# electron-builder has already set these texts, in English.
!macro customHeader
  !pragma warning push
  !pragma warning disable 6030 # LangString set multiple times
  !include "installer.vi.nsh"
  !pragma warning pop
!macroend

!ifndef BUILD_UNINSTALLER
  Var ksLanguage
  Var ksAsked

  # Runs first. Not "displayLanguageSelector": that selects the language of Windows and also asks when a choice is saved.
  !macro preInit
    StrCpy $ksAsked "0"
    StrCpy $ksLanguage ""
    ClearErrors
    FileOpen $0 "${KS_LANGUAGE_FILE}" r
    ${IfNot} ${Errors}
      FileRead $0 $ksLanguage
      FileClose $0
    ${EndIf}
    ClearErrors

    StrCpy $LANGUAGE ${LANG_ENGLISH}
    ${If} $ksLanguage == "vi"
      StrCpy $LANGUAGE ${LANG_VIETNAMESE}
    ${ElseIf} $ksLanguage != "en"
    ${AndIfNot} ${Silent}
    ${AndIfNot} ${isUpdated}
      # Cancel ends the installer here.
      !insertmacro MUI_LANGDLL_DISPLAY
      StrCpy $ksAsked "1"
    ${EndIf}
  !macroend

  # Runs after the files are in place and before the app starts, so an installation that does not finish saves nothing.
  !macro customInstall
    ${If} $ksAsked == "1"
      StrCpy $ksLanguage "en"
      ${If} $LANGUAGE == ${LANG_VIETNAMESE}
        StrCpy $ksLanguage "vi"
      ${EndIf}

      CreateDirectory "${KS_DATA_FOLDER}"
      ClearErrors
      FileOpen $0 "${KS_LANGUAGE_FILE}" w
      ${IfNot} ${Errors}
        FileWrite $0 $ksLanguage
        FileClose $0
      ${EndIf}
      # Without the file the app is English, and Settings can change that.
      ClearErrors
    ${EndIf}
  !macroend
!endif
