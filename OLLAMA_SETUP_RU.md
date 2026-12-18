# Исправление сборки и подготовка Ollama

## Ошибка Missing dll reference: lib/Jint.dll

Перед первой сборкой:
1. Закрой окно ошибки tModLoader.
2. Открой папку `TerraBlind` в `tModLoader/ModSources`.
3. Нажми правой кнопкой по `prepare_dependencies.ps1` → «Выполнить с PowerShell».
4. Дождись сообщений `Installed Jint.dll` и `Installed Acornima.dll`.
5. Убедись, что оба файла появились в папке `lib`.
6. Вернись в tModLoader и нажми `Build + Reload`.

Если Windows блокирует запуск скрипта, открой PowerShell в папке мода и выполни:
```powershell
powershell -ExecutionPolicy Bypass -File .\prepare_dependencies.ps1
```

Скрипт загружает официальные NuGet-пакеты Jint 4.17.0 и Acornima 1.7.0 и кладёт DLL в `lib`, где их ожидает `build.txt`.

## Важно про Ollama

`ollama_bridge/check_ollama.py` — только проверка доступности Ollama и ответа модели. Это ещё не полноценное подключение модели к игровым инструментам TerraBlind. Сначала добиваемся успешной сборки мода, затем отдельно подключаем и проверяем реальный цикл tool calls в игре.
