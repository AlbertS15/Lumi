# Lumi

[English](README.md) · **Русский** · [Deutsch](README.de.md) · [Español](README.es.md) · [Français](README.fr.md)

**Строка в стиле Spotlight для macOS, Windows и Linux, которая ещё и отвечает на вопросы.** Одна горячая клавиша — и вы открываете программу или файл либо спрашиваете Claude, ChatGPT, Gemini, локальную модель или любой другой подключённый ИИ. Раньше называлась ClaudeLight.

![Lumi: строка, поиск, языки и модели](docs/lumi-demo.gif)

🌐 **Сайт: [alberts15.github.io/Lumi](https://alberts15.github.io/Lumi/)**

📢 **Новости и обновления — в Telegram-канале: [t.me/+3IU-_WIhrTU4MjAy](https://t.me/+3IU-_WIhrTU4MjAy)**

| | macOS | Windows | Linux |
|---|---|---|---|
| Скачать | [`Lumi-macOS.dmg`](https://github.com/AlbertS15/Lumi/releases/latest) | [`Lumi-Setup.exe` или `Lumi-Portable.exe`](https://github.com/AlbertS15/Lumi/releases/latest) | [`.deb`, `.rpm` или `AppImage`](https://github.com/AlbertS15/Lumi/releases/latest) |
| Горячая клавиша | **⌥ Ё** — клавиша слева от 1 (на английской раскладке `` ` ``) | **Alt+Ё** — клавиша слева от 1, на любой раскладке | **Ctrl+Пробел** (Alt+Ё в GNOME и KDE занят системой) |
| Код только этой системы | ветка [`macos`](https://github.com/AlbertS15/Lumi/tree/macos) | ветка [`windows`](https://github.com/AlbertS15/Lumi/tree/windows) | папка [`linux/`](linux) в `main` |

### Быстрый старт

1. Скачайте готовый пакет для своей системы: `Lumi-macOS.dmg`, установщик или портативный `.exe` для Windows, либо `.deb`, `.rpm` или AppImage под архитектуру Linux. Исходники для установки не нужны.
2. Запустите Lumi. При первом запуске SmartScreen на Windows или Gatekeeper на macOS может предупредить об издателе. Прежде чем продолжить, проверьте, что файл скачан с официальной страницы Releases.
3. Вызовите строку глобальной клавишей **⌥+Ё** на macOS, **Alt+Ё** на Windows (клавиша слева от 1) или **Ctrl+Пробел** на Linux.

Горячую клавишу можно поменять в стартовом окне Lumi: «Изменить» под клавишами.

Интерфейс на пяти языках: English, Русский, Deutsch, Español, Français (по умолчанию — как в системе).

> Независимый проект, не связан с Anthropic, OpenAI или Google. Claude, ChatGPT и Gemini — товарные знаки их владельцев.

## Возможности

- **Поиск** программ и файлов: на Mac — по индексу Spotlight, на Windows — по меню «Пуск» и Windows Search. Lumi сама понимает, что вы ввели: поиск или вопрос.
- **Ответы прямо в строке**: печатаются по ходу, уточняющие вопросы продолжают разговор.
- **CLI-провайдеры** для ваших аккаунтов и настроенных моделей:
  - Claude — [Claude Code](https://claude.com/claude-code) (`claude`), модели Haiku, Sonnet, Opus, Fable;
  - ChatGPT Plus — [Codex CLI](https://github.com/openai/codex) (`codex login`);
  - Gemini — [Gemini CLI](https://github.com/google-gemini/gemini-cli) (вход через Google; 3.1 Pro, 3.8 Flash, 3.1 Flash-Lite);
  - OpenCode — [OpenCode CLI](https://opencode.ai/) (`opencode`, Windows и Linux, модель по умолчанию из CLI).
- **Роли и Markdown** (Windows и Linux): выберите роль рядом с моделью. Выбор действует со следующего запроса. Кнопка «Копировать Markdown» помещает запрос, контекст и ответ в буфер обмена.
- **Спросить в ChatGPT** (⇧⌘↩ / Ctrl+Shift+Enter) — открывает chatgpt.com с вашим вопросом.
- **Любой OpenAI-совместимый сервис**: OpenRouter, OpenAI, DeepSeek, Groq, Mistral, YandexGPT, GigaChat.
- **Локальные модели** через Ollama и LM Studio — бесплатно, без интернета, работают в любой стране.
- Ключи хранятся в Связке ключей macOS / зашифрованы средствами Windows / в файле настроек, доступном только вам, на Linux. Иконка в строке меню или в трее, стартовое окно, запуск при входе, удаление в один клик.

## macOS

**Установка.** Скачайте `Lumi-macOS.dmg` со страницы [Releases](https://github.com/AlbertS15/Lumi/releases/latest) и перетащите Lumi в «Программы». Приложение не подписано сертификатом Apple, поэтому первый запуск — правый клик → «Открыть» → «Открыть».

**Обновление.** Скачайте новую версию и замените старую. Если стоял ClaudeLight, Lumi сама закроет его и уберёт в Корзину, а настройки перенесёт.

**Удаление.** Стартовое окно или меню призрака в строке меню → «Удалить Lumi…».

**Сборка из исходников.** Нужны macOS 14+ и Xcode Command Line Tools (`xcode-select --install`):

```bash
./build.sh
```

Скрипт соберёт `build/Lumi.app` и установит его в `~/Applications`. Код: `Sources/` (AppKit + SwiftUI), иконка рисуется `Icon/make_icon.swift`.

## Windows

**Установка.** Скачайте со страницы [Releases](https://github.com/AlbertS15/Lumi/releases/latest) установщик `Lumi-Setup-….exe` (права администратора не нужны) или `Lumi-Portable-….exe` (без установки). SmartScreen может предупредить о неизвестном издателе: «Подробнее» → «Выполнить в любом случае».

**Обновление.** Запустите новый установщик: он заменит старую версию, в том числе ClaudeLight, и перенесёт настройки и автозапуск.

**Удаление.** «Параметры» → «Приложения» → Lumi → «Удалить».

**Сборка из исходников.** Нужен .NET 8 SDK:

```powershell
dotnet publish windows/Lumi/Lumi.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o dist/app
```

Установщик собирается [Inno Setup](https://jrsoftware.org/isinfo.php) из `windows/installer/Lumi.iss`. Код: `windows/Lumi/` (WPF, .NET 8).

## Linux

**Установка в Ubuntu, Debian, Mint или Fedora.** Скачайте `.deb` или `.rpm` со страницы [Releases](https://github.com/AlbertS15/Lumi/releases/latest) и установите, FUSE не нужен:

```bash
sudo apt install ./Lumi-*-amd64.deb
sudo dnf install ./Lumi-*-x86_64.rpm
```

**ARM (aarch64): Linux на Mac с Apple Silicon в UTM, ARM-ноутбуки.** Те же файлы для ARM: `Lumi-*-arm64.deb`, `Lumi-*-aarch64.rpm` и `Lumi-aarch64.AppImage`.

**Любой другой дистрибутив.** Скачайте `Lumi-x86_64.AppImage` со страницы [Releases](https://github.com/AlbertS15/Lumi/releases/latest), затем:

```bash
chmod +x Lumi-x86_64.AppImage
./Lumi-x86_64.AppImage
```

Если ругается на FUSE, запустите с `--appimage-extract-and-run` или установите `libfuse2`.

**Горячая клавиша.** По умолчанию Ctrl+Пробел. На X11 Lumi назначает её сама, в GNOME на Wayland добавляет сочетание в настройки клавиатуры GNOME. В других окружениях на Wayland стартовое окно покажет команду `lumi --toggle`, которую нужно назначить на клавишу в настройках системы.

**Модели без интернета.** «Установить Lumi» распаковывает Ollama в `~/.local/share/lumi` (без sudo), проверив её SHA-256, и настраивает модель.

**Сборка из исходников.** Нужен .NET 8 SDK: `./linux/package.sh` собирает `dist/Lumi-x86_64.AppImage` (на ARM-машине или с `LUMI_ARCH=arm64` — `dist/Lumi-aarch64.AppImage`). Код: `linux/Lumi/` (Avalonia, .NET 8), общий с `windows/Lumi/` в части ИИ, настроек и строк.

**Lumi OS (эксперимент)** — отдельный проект. Для работы Lumi он не нужен. [AlbertS15/Lumi-OS](https://github.com/AlbertS15/Lumi-OS)

## Клавиши

| Клавиша | Действие |
|---|---|
| ↩ | открыть файл или спросить модель |
| ⌘↩ / Ctrl+↩ | всегда спросить модель |
| ⇧⌘↩ / Ctrl+Shift+↩ | спросить в ChatGPT |
| ⌥↩ / Alt+↩ | показать файл в Finder / Проводнике |
| ↑ ↓ | выбрать результат |
| ⌘C / Ctrl+C | скопировать ответ |
| esc | остановить ответ, назад, закрыть |

## Для разработчиков

- `main` — единый монорепозиторий: `Sources/` для macOS, `windows/` для Windows и `linux/` для Linux.
- GitHub Actions пересобирает ветки `macos` и `windows` из `main`. Для приложения Android есть ветка `android`.
- `strings/strings.json` — тексты интерфейса на всех языках. После правки: `python3 strings/generate.py` — пересоздаёт `Sources/Strings.swift` и `windows/Lumi/Strings.cs`.
- Чтобы добавить или переопределить роль, закройте Lumi и откройте `settings.json` в `%APPDATA%\Lumi` (Windows) или `~/.config/Lumi` (Linux). В массив `RolePresets` добавьте объект с полями `Id`, `Name` и `Instruction`. Для переопределения укажите существующий ID: `default`, `code-review`, `fix-refactor`, `concise` или `translate`.

**Выпуск версии.** Написать заметку `release-notes/vX.Y.Z.html` (по-русски, HTML Telegram: `<b>`, `<i>`, `<a>`, `<code>`, до ~3900 символов), затем:

```bash
git tag -a vX.Y.Z -m "Lumi X.Y.Z" && git push origin vX.Y.Z
```

GitHub Actions соберёт обе версии, проверит Windows-версию со скриншотами, опубликует релиз с текстом заметки и отправит её в Telegram-канал (если заданы секреты `TELEGRAM_BOT_TOKEN` и `TELEGRAM_CHAT_ID`). Повторить пост вручную: Actions → «Post release to Telegram».

## Лицензия

[MIT](LICENSE) © 2026 AlbertS15
