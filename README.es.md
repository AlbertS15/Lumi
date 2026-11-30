# Lumi

[English](README.md) · [Русский](README.ru.md) · [Deutsch](README.de.md) · **Español** · [Français](README.fr.md)

**Una barra al estilo de Spotlight para macOS, Windows y Linux que además responde preguntas.** Con un atajo abres una aplicación o un archivo, o preguntas a Claude, ChatGPT, Gemini, un modelo local o cualquier otra IA que conectes. Antes se llamaba ClaudeLight.

![Lumi: la barra, la búsqueda, los idiomas y los modelos](docs/lumi-demo.gif)

🌐 **Sitio web: [alberts15.github.io/Lumi](https://alberts15.github.io/Lumi/)**

📢 **Novedades y actualizaciones — canal de Telegram (en ruso): [t.me/+3IU-_WIhrTU4MjAy](https://t.me/+3IU-_WIhrTU4MjAy)**

| | macOS | Windows | Linux |
|---|---|---|---|
| Descargar | [`Lumi-macOS.dmg`](https://github.com/AlbertS15/Lumi/releases/latest) | [`Lumi-Setup.exe` o `Lumi-Portable.exe`](https://github.com/AlbertS15/Lumi/releases/latest) | [`.deb`, `.rpm` o `AppImage`](https://github.com/AlbertS15/Lumi/releases/latest) |
| Atajo | **⌥ + la tecla a la izquierda del 1** | **Alt + la tecla a la izquierda del 1** (`` ` ``, º, Ё, ^ — cualquier distribución) | **Ctrl+Espacio** (Alt + la tecla a la izquierda del 1 ya la usan GNOME y KDE) |
| Solo el código de esta plataforma | rama [`macos`](https://github.com/AlbertS15/Lumi/tree/macos) | rama [`windows`](https://github.com/AlbertS15/Lumi/tree/windows) | carpeta [`linux/`](linux) en `main` |

### Inicio rápido

1. Descarga el paquete de tu sistema: `Lumi-macOS.dmg`, el instalador o el `.exe` portátil para Windows, o un `.deb`, `.rpm` o AppImage de Linux para tu arquitectura. No necesitas el código fuente.
2. Abre Lumi. En el primer inicio, SmartScreen de Windows o Gatekeeper de macOS pueden mostrar un aviso sobre el editor. Antes de continuar, comprueba que el archivo viene de la página oficial de Releases.
3. Abre la barra con el atajo global **⌥ + la tecla a la izquierda del 1** en macOS, **Alt + la tecla a la izquierda del 1** en Windows o **Ctrl+Espacio** en Linux.

El atajo se puede cambiar en la ventana de bienvenida de Lumi: «Cambiar» bajo las teclas.

Interfaz en cinco idiomas: English, Русский, Deutsch, Español, Français (por defecto, el del sistema).

> Proyecto independiente, sin relación con Anthropic, OpenAI ni Google. Claude, ChatGPT y Gemini son marcas de sus propietarios.

## Funciones

- **Búsqueda** de aplicaciones y archivos: el índice de Spotlight en Mac, el menú Inicio y Windows Search en Windows. Lumi distingue sola una búsqueda de una pregunta.
- **Respuestas en la propia barra**, que se escriben a medida que llegan; las preguntas de seguimiento continúan la conversación.
- **Proveedores por CLI** para tus cuentas y modelos configurados:
  - Claude — [Claude Code](https://claude.com/claude-code) (`claude`): Haiku, Sonnet, Opus, Fable;
  - ChatGPT Plus — [Codex CLI](https://github.com/openai/codex) (`codex login`);
  - Gemini — [Gemini CLI](https://github.com/google-gemini/gemini-cli) (inicio de sesión con Google; 3.1 Pro, 3.8 Flash, 3.1 Flash-Lite);
  - OpenCode — [OpenCode CLI](https://opencode.ai/) (`opencode`, Windows y Linux, usa el modelo predeterminado de la CLI).
- **Roles y Markdown** (Windows y Linux): elige un rol junto al modelo para la próxima consulta. «Copiar Markdown» copia la consulta, el contexto y la respuesta al portapapeles.
- **Preguntar en ChatGPT** (⇧⌘↩ / Ctrl+Mayús+Intro) abre chatgpt.com con tu pregunta.
- **Cualquier servicio compatible con OpenAI**: OpenRouter, OpenAI, DeepSeek, Groq, Mistral, YandexGPT, GigaChat.
- **Modelos locales** con Ollama y LM Studio: gratis, sin conexión y en cualquier país.
- Las claves se guardan en el Llavero de macOS o cifradas por Windows o, en Linux, en un archivo de ajustes que solo tú puedes leer. Icono en la barra de menús o en la bandeja, ventana de bienvenida, inicio con la sesión y desinstalación en un clic.

## macOS

**Instalación.** Descarga `Lumi-macOS.dmg` desde [Releases](https://github.com/AlbertS15/Lumi/releases/latest) y arrastra Lumi a Aplicaciones. La app no está firmada con un certificado de Apple, así que la primera vez: clic derecho → Abrir → Abrir.

**Actualización.** Descarga la nueva versión y sustituye la anterior. Si tienes ClaudeLight, Lumi lo cierra, lo mueve a la Papelera y conserva los ajustes.

**Desinstalación.** Ventana de bienvenida o menú del fantasma en la barra de menús → «Desinstalar Lumi…».

**Compilar desde el código.** Requiere macOS 14+ y las Command Line Tools de Xcode (`xcode-select --install`):

```bash
./build.sh
```

Compila `build/Lumi.app` y lo instala en `~/Applications`. Código: `Sources/` (AppKit + SwiftUI); el icono lo dibuja `Icon/make_icon.swift`.

## Windows

**Instalación.** Desde [Releases](https://github.com/AlbertS15/Lumi/releases/latest), descarga el instalador `Lumi-Setup-….exe` (no requiere permisos de administrador) o `Lumi-Portable-….exe` (sin instalación). Si SmartScreen avisa de un editor desconocido: «Más información» → «Ejecutar de todas formas».

**Actualización.** Ejecuta el nuevo instalador: sustituye la versión anterior, también ClaudeLight, y conserva los ajustes y el inicio con Windows.

**Desinstalación.** Configuración → Aplicaciones → Lumi → Desinstalar.

**Compilar desde el código.** Requiere el SDK de .NET 8:

```powershell
dotnet publish windows/Lumi/Lumi.csproj -c Release -r win-x64 --self-contained -p:PublishSingleFile=true -o dist/app
```

El instalador se genera con [Inno Setup](https://jrsoftware.org/isinfo.php) a partir de `windows/installer/Lumi.iss`. Código: `windows/Lumi/` (WPF, .NET 8).

## Linux

**Instalar en Ubuntu, Debian, Mint o Fedora.** Descarga el `.deb` o el `.rpm` de [Releases](https://github.com/AlbertS15/Lumi/releases/latest) e instálalo, sin FUSE:

```bash
sudo apt install ./Lumi-*-amd64.deb
sudo dnf install ./Lumi-*-x86_64.rpm
```

**Cualquier otra distribución.** Descarga `Lumi-x86_64.AppImage` de [Releases](https://github.com/AlbertS15/Lumi/releases/latest) y luego:

```bash
chmod +x Lumi-x86_64.AppImage
./Lumi-x86_64.AppImage
```

Si se queja de FUSE, ábrelo con `--appimage-extract-and-run` o instala `libfuse2`.

**Atajo.** Ctrl+Espacio por defecto. En X11 Lumi lo toma él mismo; en GNOME con Wayland añade un atajo en los ajustes de teclado de GNOME. En otros escritorios Wayland la ventana de bienvenida muestra el comando `lumi --toggle` para asignarlo a una tecla en los ajustes del sistema.

**Modelos sin internet.** «Instalar Lumi» descomprime Ollama en `~/.local/share/lumi` (sin sudo) tras comprobar su SHA-256 y prepara el modelo.

**Compilar.** Necesita el SDK de .NET 8: `./linux/package.sh` crea `dist/Lumi-x86_64.AppImage`. Código: `linux/Lumi/` (Avalonia, .NET 8).

**Lumi OS (experimental)** es un proyecto independiente. Lumi funciona por su cuenta. [AlbertS15/Lumi-OS](https://github.com/AlbertS15/Lumi-OS)

## Teclas

| Tecla | Acción |
|---|---|
| ↩ | abrir el archivo o preguntar al modelo |
| ⌘↩ / Ctrl+↩ | preguntar siempre al modelo |
| ⇧⌘↩ / Ctrl+Mayús+↩ | preguntar en ChatGPT |
| ⌥↩ / Alt+↩ | mostrar el archivo en el Finder / Explorador |
| ↑ ↓ | elegir un resultado |
| ⌘C / Ctrl+C | copiar la respuesta |
| esc | detener la respuesta, volver, cerrar |

## Para desarrolladores

- `main` es el monorepo: `Sources/` para macOS, `windows/` para Windows y `linux/` para Linux.
- GitHub Actions regenera las ramas `macos` y `windows` a partir de `main`. La rama `android` contiene la aplicación para Android.
- `strings/strings.json` reúne todos los textos de la interfaz en todos los idiomas. Tras editarlo, ejecuta `python3 strings/generate.py`.
- Para añadir o sobrescribir un rol, cierra Lumi y edita `settings.json` en `%APPDATA%\Lumi` (Windows) o `~/.config/Lumi` (Linux). Añade a `RolePresets` un objeto con `Id`, `Name` e `Instruction`. Para sobrescribir un rol, usa su ID: `default`, `code-review`, `fix-refactor`, `concise` o `translate`.

Cómo publicar una versión: consulta el [README en inglés](README.md#for-developers).

## Licencia

[MIT](LICENSE) © 2026 AlbertS15
