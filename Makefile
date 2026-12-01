# The dev loop in one command: build.ps1 compiles and installs the helper, then the theme folder is
# copied over the installed Kippix_Kipping0 theme. Playnite must be closed first - build.ps1 checks
# for it, and it replaces the add-on under it.
#
#   make           both steps, in that order
#   make helper    just build.ps1: compiles the helper, makes the .pext, installs it into Playnite
#   make theme     just the theme copy (a mirror: files taken out of the repo are taken out of the
#                  installed theme too, the way Playnite updates it)
#
# PLAYNITE says where Playnite is, for the theme copy's destination (build.ps1 finds Playnite itself,
# and knows this path too). Override with: make PLAYNITE="D:\Apps\Playnite"

PLAYNITE ?= C:\Software\Playnite

.PHONY: all helper theme

all: helper theme

helper:
	powershell.exe -NoProfile -ExecutionPolicy Bypass -File Source/KippixHelper/build.ps1

theme:
	powershell.exe -NoProfile -Command '$$pn="$(PLAYNITE)"; if (Test-Path "$$pn\unins000.exe") { $$dst="$$env:APPDATA\Playnite\Themes\Fullscreen\Kippix_Kipping0" } else { $$dst="$$pn\Themes\Fullscreen\Kippix_Kipping0" }; robocopy "$(CURDIR)/Source/Kippix" $$dst /MIR; if ($$LASTEXITCODE -ge 8) { Write-Host "theme copy failed (robocopy $$LASTEXITCODE)"; exit 1 }; Write-Host "theme copied to $$dst"'
