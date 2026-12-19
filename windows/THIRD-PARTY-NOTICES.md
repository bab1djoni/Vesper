# Vesper для Windows — сторонние компоненты и лицензии

Vesper использует следующие сторонние компоненты. Полные тексты лицензий лежат рядом с исполняемым файлом.

## Библиотеки и шрифты

| Компонент | Версия | Лицензия | Авторы / источник |
| --- | --- | --- | --- |
| Microsoft.Web.WebView2 | 1.0.4402.50 | Microsoft WebView2 SDK, см. LICENSE-WEBVIEW2.txt и NOTICE-WEBVIEW2.txt | Microsoft |
| LibVLCSharp | 3.10.2 | LGPL-2.1-or-later | VideoLAN — https://code.videolan.org/videolan/LibVLCSharp |
| LibVLCSharp.WPF | 3.10.2 | LGPL-2.1-or-later | VideoLAN — https://code.videolan.org/videolan/LibVLCSharp |
| VideoLAN.LibVLC.Windows (LibVLC) | 3.0.24 | LGPL-2.1-or-later | VideoLAN — https://www.videolan.org/vlc/ |
| Onest | из `app/src/main/assets/fonts` | SIL Open Font License 1.1 | The Onest Project Authors — https://github.com/googlefonts/onest |
| Unbounded | из `app/src/main/assets/fonts` | SIL Open Font License 1.1 | The Unbounded Project Authors — https://github.com/googlefonts/unbounded |

Полный текст LGPL 2.1 для LibVLCSharp и LibVLC находится в файле `LICENSE-LIBVLC.txt`.
Тексты SIL OFL 1.1 для шрифтов — в файлах `LICENSE-ONEST.txt` и `LICENSE-UNBOUNDED.txt`.

LibVLCSharp и LibVLC распространяются по лицензии GNU Lesser General Public License версии 2.1 или любой более поздней версии. Исходный код LibVLCSharp доступен по адресу https://code.videolan.org/videolan/LibVLCSharp, исходный код LibVLC и видеоплеера VLC — на https://www.videolan.org/. Пользователь вправе заменить библиотеки LibVLCSharp/LibVLC совместимыми версиями; для этого достаточно заменить соответствующие DLL и папку `libvlc` рядом с `Vesper.exe`.

## Движок `vesper-engine.exe` и библиотека `vesper_playback.dll`

Cargo собирает движок и библиотеку воспроизведения из `engine/torrent`. Список версий зависимостей хранится в `engine/torrent/Cargo.lock`.
Движок использует Tokio для обмена с пирами, reqwest и rustls для HTTPS, scraper для разбора страниц и serde_json для обмена с приложением.
Тексты лицензий поставляются в `LICENSE-ENGINE.txt` и `LICENSE-RUST.txt`.

## Каталоги, постеры и онлайн-источники

Vesper не размещает рекламу и не встраивает рекламные SDK. Данные каталога, постеры, описания и онлайн-варианты поступают от сторонних сервисов (в том числе TMDB, Shikimori, AniLiberty, AnimeVost, StudioMir/TSM, AniMedia, SameBand, AniDUB и зеркал каталога). Права на постеры, кадры и описания принадлежат их правообладателям. Приложение не хранит видео на своих серверах: онлайн-потоки и торренты открываются напрямую из указанных источников.

Приложение запускает торрент только по явной команде пользователя и после отдельного подтверждения.

## Проверка целостности

Пакеты NuGet восстанавливаются в фиксированных версиях, указанных в `Vesper.csproj`:

```xml
<PackageReference Include="LibVLCSharp.WPF" Version="3.10.2" />
<PackageReference Include="VideoLAN.LibVLC.Windows" Version="3.0.24" />
```

Шрифты и лицензии входят в вывод сборки и публикации рядом с `Vesper.exe`.
