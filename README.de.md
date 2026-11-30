# Lumi

[English](README.md) · [Русский](README.ru.md) · **Deutsch** · [Español](README.es.md) · [Français](README.fr.md)

**Eine Leiste im Stil von Spotlight für macOS, Windows und Linux, die auch Fragen beantwortet.** Ein Tastenkürzel öffnet ein Programm oder eine Datei – oder fragt Claude, ChatGPT, Gemini, ein lokales Modell oder jede andere verbundene KI. Hieß früher ClaudeLight.

![Lumi: Leiste, Suche, Sprachen und Modelle](docs/lumi-demo.gif)

🌐 **Website: [alberts15.github.io/Lumi](https://alberts15.github.io/Lumi/)**

📢 **Neuigkeiten und Updates – Telegram-Kanal (auf Russisch): [t.me/+3IU-_WIhrTU4MjAy](https://t.me/+3IU-_WIhrTU4MjAy)**

| | macOS | Windows | Linux |
|---|---|---|---|
| Download | [`Lumi-macOS.dmg`](https://github.com/AlbertS15/Lumi/releases/latest) | [`Lumi-Setup.exe` oder `Lumi-Portable.exe`](https://github.com/AlbertS15/Lumi/releases/latest) | [`.deb`, `.rpm` oder `AppImage`](https://github.com/AlbertS15/Lumi/releases/latest) |
| Tastenkürzel | **⌥ + Taste links neben der 1** (auf deutscher Tastatur ⌥ ^) | **Alt + Taste links neben der 1** (`` ` ``, ^, Ё, ² – jedes Layout) | **Strg+Leertaste** (Alt + Taste links neben der 1 belegen GNOME und KDE) |
| Nur der Code dieser Plattform | Branch [`macos`](https://github.com/AlbertS15/Lumi/tree/macos) | Branch [`windows`](https://github.com/AlbertS15/Lumi/tree/windows) | Ordner [`linux/`](linux) in `main` |

### Schnellstart

1. Laden Sie das fertige Paket für Ihr System: `Lumi-macOS.dmg`, das Windows-Installationsprogramm oder die portable `.exe`, unter Linux eine passende `.deb`-, `.rpm`- oder AppImage-Datei. Die Quellcodearchive brauchen Sie dafür nicht.
2. Starten Sie Lumi. Beim ersten Start kann Windows SmartScreen oder macOS Gatekeeper vor dem Herausgeber warnen. Prüfen Sie vor dem Fortfahren, ob die Datei von der offiziellen Releases-Seite stammt.
3. Öffnen Sie die Leiste systemweit mit **⌥ + Taste links neben der 1** auf dem Mac, **Alt + Taste links neben der 1** unter Windows oder **Strg+Leertaste** unter Linux.

Das Tastenkürzel lässt sich im Startfenster von Lumi ändern: „Ändern“ unter den Tasten.

Oberfläche in fünf Sprachen: English, Русский, Deutsch, Español, Français (standardmäßig die Systemsprache).

> Ein unabhängiges Projekt, nicht mit Anthropic, OpenAI oder Google verbunden. Claude, ChatGPT und Gemini sind Marken ihrer Inhaber.

## Funktionen

- **Suche** nach Programmen und Dateien: über den Spotlight-Index auf dem Mac, über das Startmenü und Windows Search unter Windows. Lumi erkennt selbst, ob Sie suchen oder fragen.
- **Antworten direkt in der Leiste**, Wort für Wort; Rückfragen setzen das Gespräch fort.
- **CLI-Anbieter** für Ihre bestehenden Konten und eingerichteten Modelle:
  - Claude – [Claude Code](https://claude.com/claude-code) (`claude`): Haiku, Sonnet, Opus, Fable;
  - ChatGPT Plus – [Codex CLI](https://github.com/openai/codex) (`codex login`);
  - Gemini – [Gemini CLI](https://github.com/google-gemini/gemini-cli) (Anmeldung mit Google; 3.1 Pro, 3.8 Flash, 3.1 Flash-Lite);
  - OpenCode – [OpenCode CLI](https://opencode.ai/) (`opencode`; Windows und Linux, mit dem CLI-Standardmodell).
- **Rollen und Markdown** (Windows und Linux): Wählen Sie neben dem Modell eine Rolle für die nächste Anfrage. „Markdown kopieren“ legt Anfrage, Kontext und Antwort in die Zwischenablage.
- **In ChatGPT fragen** (⇧⌘↩ / Strg+Umschalt+Enter) öffnet chatgpt.com mit Ihrer Frage.
- **Jeder OpenAI-kompatible Dienst**: OpenRouter, OpenAI, DeepSeek, Groq, Mistral, YandexGPT, GigaChat.
- **Lokale Modelle** über Ollama und LM Studio – kostenlos, offline, in jedem Land.
- Schlüssel liegen im macOS-Schlüsselbund bzw. werden von Windows verschlüsselt bzw. unter Linux in einer nur für dich lesbaren Einstellungsdatei. Symbol in Menüleiste oder Infobereich, Startfenster, Start bei Anmeldung, Deinstallation per Klick.

## macOS

**Installation.** `Lumi-macOS.dmg` unter [Releases](https://github.com/AlbertS15/Lumi/releases/latest) laden und Lumi in „Programme“ ziehen. Die App ist nicht mit einem Apple-Zertifikat signiert, daher beim ersten Start: Rechtsklick → „Öffnen“ → „Öffnen“.

**Update.** Neue Version laden und die alte ersetzen. Ist ClaudeLight installiert, beendet Lumi es, legt es in den Papierkorb und übernimmt die Einstellungen.

**Deinstallation.** Startfenster oder Menü des Geistes in der Menüleiste → „Lumi deinstallieren…“.

**Aus dem Quellcode bauen.** Benötigt macOS 14+ und die Xcode Command Line Tools (`xcode-select --install`):

```bash
./build.sh
```

Baut `build/Lumi.app` und installiert es in `~/Applications`. Code: `Sources/` (AppKit + SwiftUI); das Symbol zeichnet `Icon/make_icon.swift`.

## Windows

**Installation.** Unter [Releases](https://github.com/AlbertS15/Lumi/releases/latest) das Installationsprogramm `Lumi-Setup-….exe` (keine Administratorrechte nötig) oder `Lumi-Portable-….exe` (ohne Installation) laden. Warnt SmartScreen vor einem unbekannten Herausgeber: „Weitere Informationen“ → „Trotzdem ausführen“.

**Update.** Neues Installationsprogramm starten: Es ersetzt die alte Version, auch ClaudeLight, und übernimmt Einstellungen und Autostart.

**Deinstallation.** Einstellungen → Apps → Lumi → Deinstallieren.

**Aus dem Quellcode bauen.** Benötigt das .NET 8 SDK:

```powershell
dotnet publish windows/Lumi/Lumi.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o dist/app
```

Das Installationsprogramm entsteht mit [Inno Setup](https://jrsoftware.org/isinfo.php) aus `windows/installer/Lumi.iss`. Code: `windows/Lumi/` (WPF, .NET 8).

## Linux

**Installieren unter Ubuntu, Debian, Mint oder Fedora.** Die `.deb` oder `.rpm` von [Releases](https://github.com/AlbertS15/Lumi/releases/latest) laden und installieren, ohne FUSE:

```bash
sudo apt install ./Lumi-*-amd64.deb
sudo dnf install ./Lumi-*-x86_64.rpm
```

**Jede andere Distribution.** `Lumi-x86_64.AppImage` von [Releases](https://github.com/AlbertS15/Lumi/releases/latest) laden, dann:

```bash
chmod +x Lumi-x86_64.AppImage
./Lumi-x86_64.AppImage
```

Bei einer Meldung zu FUSE mit `--appimage-extract-and-run` starten oder `libfuse2` installieren.

**Tastenkürzel.** Standard ist Strg+Leertaste. Unter X11 belegt Lumi es selbst, unter GNOME mit Wayland trägt es ein Kürzel in GNOMEs Tastatureinstellungen ein. Auf anderen Wayland-Desktops zeigt das Startfenster den Befehl `lumi --toggle`, den du in den Systemeinstellungen einer Taste zuweist.

**Offline-Modelle.** „Lumi installieren“ entpackt Ollama nach Prüfung der SHA-256 nach `~/.local/share/lumi` (ohne sudo) und richtet das Modell ein.

**Aus dem Quellcode bauen.** Braucht das .NET 8 SDK: `./linux/package.sh` baut `dist/Lumi-x86_64.AppImage`. Code: `linux/Lumi/` (Avalonia, .NET 8).

**Lumi OS (experimentell)** ist ein eigenständiges Projekt. Lumi läuft unabhängig davon. [AlbertS15/Lumi-OS](https://github.com/AlbertS15/Lumi-OS)

## Tasten

| Taste | Aktion |
|---|---|
| ↩ | Datei öffnen oder Modell fragen |
| ⌘↩ / Strg+↩ | immer das Modell fragen |
| ⇧⌘↩ / Strg+Umschalt+↩ | in ChatGPT fragen |
| ⌥↩ / Alt+↩ | Datei im Finder / Explorer zeigen |
| ↑ ↓ | Ergebnis wählen |
| ⌘C / Strg+C | Antwort kopieren |
| esc | Antwort stoppen, zurück, schließen |

## Für Entwickler

- `main` ist das gemeinsame Repository: `Sources/` für macOS, `windows/` für Windows und `linux/` für Linux.
- GitHub Actions baut die Branches `macos` und `windows` aus `main` neu. Im Branch `android` liegt die Android-App.
- `strings/strings.json` enthält alle Oberflächentexte in allen Sprachen. Nach Änderungen `python3 strings/generate.py` ausführen.
- Beenden Sie Lumi, um in `settings.json` Rollen hinzuzufügen oder zu überschreiben. Die Datei liegt unter `%APPDATA%\Lumi` (Windows) oder `~/.config/Lumi` (Linux). Ergänzen Sie in `RolePresets` ein Objekt mit `Id`, `Name` und `Instruction`. Zum Überschreiben verwenden Sie eine vorhandene ID: `default`, `code-review`, `fix-refactor`, `concise` oder `translate`.

Details zum Veröffentlichen einer Version: siehe [englische README](README.md#for-developers).

## Lizenz

[MIT](LICENSE) © 2026 AlbertS15
