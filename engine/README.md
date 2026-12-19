# Торрент-движок Vesper

Все три приложения запускают одну и ту же программу на Rust из [torrent](torrent). Для Windows это `vesper-engine.exe`, для macOS — `vesper-engine`, для Android TV — исполняемый файл `libvesper.so`. Клиенты передают команды через stdin и получают ответы через stdout.

Команда `search` ищет и ранжирует раздачи. Команда `play` открывает сессию, загружает метаданные и выбирает файл. Плеер и загрузчик читают файл по смещению. Для [просмотра на macOS](../macos/Engine/README.md) движок принимает HTTP Range на локальном порту. Когда клиент закрывает stdin, движок завершает сессию.

В `torrent/src` находятся поиск пиров через DHT, приём PEX, получение метаданных, чтение блоков по TCP и проверка SHA-1. Движок подключается к публичным IPv4-адресам. Он не принимает входящие соединения от пиров, не раздаёт файлы и не использует трекеры или веб-сиды.

Для каждой сессии движок открывает временный файл в рабочем каталоге. В нём хранится до 128 МиБ проверенных фрагментов. При перемотке движок отменяет запросы за пределами нового диапазона. При необходимости он повторно скачивает вытесненные фрагменты. Окно опережающего чтения составляет 12 МиБ с округлением до целых фрагментов. Лимит в 32 МиБ относится только к непроверенным данным видео в памяти. Загрузчик Windows отдельно записывает итоговый файл.

## Проверка и сборка

Выполняйте команды из корня репозитория. Сборка проверена с Rust 1.94.0 и Cargo.

```sh
cargo test --manifest-path engine/torrent/Cargo.toml --locked --features loopback-test
```

Флаг `loopback-test` включает подключение к локальному сиду в тестовой сборке. Тесты проверяют выбор версии серии, HTTP Range, перемотку, передачу 112 и 144 МиБ с побайтовой сверкой и возврат к началу.

Для проверки DHT укажите в `VESPER_TEST_TORRENT` абсолютный путь к публичному однофайловому торренту v1 и выполните `cargo test --manifest-path engine/torrent/Cargo.toml --locked --lib public_torrent -- --ignored`. Движок получает метаданные по хешу и сверяет первый фрагмент с исходным торрентом.

### Windows

Установите цель Rust и MinGW-w64 x64. Добавьте каталог с `gcc` и `dlltool` в `PATH`. Скрипт `test.ps1` запускает тест на публичной раздаче только при заданной переменной `VESPER_TEST_TORRENT`.

```powershell
rustup target add x86_64-pc-windows-gnu
.\engine\test.ps1
.\windows\build.ps1
```

### macOS

Команда `bash macos/build.sh` собирает движок и приложение. [Требования к сборке](../macos/README.md#сборка-из-исходников).

### Android TV

Нужны Python 3.9 или новее и Android NDK (проверено с r28c). Задайте `ANDROID_NDK_HOME`. После изменения движка обновите все четыре файла в `app/src/main/jniLibs` перед сборкой Gradle.

```sh
rustup target add armv7-linux-androideabi aarch64-linux-android i686-linux-android x86_64-linux-android
python3 engine/build-android.py
bash gradlew :app:testDebugUnitTest :app:assembleDebug
```

В PowerShell выполните `.\engine\build-android.ps1` и `.\gradlew.bat :app:testDebugUnitTest :app:assembleDebug`.

### Лицензии

После обновления `Cargo.lock` выполните `cargo fetch --manifest-path engine/torrent/Cargo.toml --locked` и `python3 engine/notices.py`. Команда `python3 engine/notices.py --check` сверяет файлы лицензий с локальным кэшем Cargo.
