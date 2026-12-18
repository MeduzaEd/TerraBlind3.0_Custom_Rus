# TerraBlind — Статус проекта (Autonomous AI Companion Rebuild)

Дата обновления: 2026-12-18  
Базовый архив: `TerraBlind_Full_Source_Update_2026-12-18.zip` (оригинал сохранён без изменений)  
Целевая среда: Terraria `1.4.4.9`, tModLoader `2026.10.3.1` (`stable`), `.NET 8.0.0`, Windows x64, Ollama `qwen2.5:3b` (`http://127.0.0.1:11434`), TerraBlind API (`http://127.0.0.1:17878`).

## Реализованные изменения

### Новые модули
- `Infra/AiLog.cs` — структурированное логирование с ограничением частоты повторов по категориям: `[AI:WORLD]`, `[AI:DECISION]`, `[AI:TASK]`, `[AI:FOLLOW]`, `[AI:COMBAT]`, `[AI:NETWORK]`, `[AI:PERMISSION]`, `[AI:OLLAMA]`, `[AI:SCRIPT]`, `[AI:FAIRPLAY]`.
- `Agent/CompanionPermissions.cs` — серверно-авторитетная система прав доступа (`OWNER`, `TRUSTED`, `DENIED`) с гранулярными флагами (`FollowPlayer`, `GatherResources`, `Build`, `CombatAssist`, `CancelTasks`, `AssignTasks`, `Explore`, `ChangeTargetPlayer`), `AllowOtherPlayersControl = false` по умолчанию и сохранением в `Main.SavePath/TerraBlindPermissions.json`.
- `Agent/CompanionTasks.cs` — менеджер задач с очередью, приоритетами, паузой, возобновлением, отменой, историей (до 30 записей) и повторным запуском при включённом `TaskRecoveryEnabled`.
- `Agent/CompanionFollow.cs` — честный контроллер сопровождения и помощи игроку (`Idle`, `Following`, `CatchingUp`, `Blocked`, `HelpingPlayer`, `Waiting`, `Returning`) без телепортации: обычное движение, прыжки, `RecedingNav` и помощь в бою рядом с сопровождаемым игроком.
- `Agent/CompanionDecisionLoop.cs` — непрерывный асинхронный цикл принятия решений (`DecisionIntervalMs = 1500` мс) через локальную Ollama `qwen2.5:3b`, со строгой валидацией JSON-действий, защитой от дублирующихся циклов, обработкой таймаутов, ретраев (`MaxRetries`) и срочных событий.

### Изменённые файлы
- `Infra/Config.cs` — добавлены настройки `EnableAutonomousAI`, `EnableContinuousDecisionLoop`, `DecisionIntervalMs`, `AllowOtherPlayersControl`, `FollowPlayerEnabled`, `AssistPlayerEnabled`, `FollowDistance`, `TaskQueueEnabled`, `TaskRecoveryEnabled`, `OllamaEndpoint`, `OllamaModel`, `RequestTimeout`, `MaxRetries`; сохранены `EnableFairPlay = true`, `FastMining = false`, `AgentBaseUrl`, `AgentModel`.
- `Infra/BackgroundAutomation.cs` — добавлена защита от `NullReferenceException` / `ObjectDisposedException` в `LocalNavigation`.
- `Perception/StateSnapshotPlayer.cs` — баффы `AlwaysGillsAndShine` заблокированы при `EnableFairPlay = true`; подключён `CompanionFollow.Tick(Player)` в `SetControls()`.
- `Nav/NavigationTestTool.cs` — телепортация `player.Teleport` заблокирована при `EnableFairPlay = true`.
- `Agent/Script.cs` — расширено логирование отмены/таймаута скриптов (`[AI:SCRIPT]`: имя скрипта, задача, инициатор, причина, длительность, таймаут, состояние) и добавлена обработка `ObjectDisposedException`.
- `Agent/NativeAgent.cs` — подключены запуск/остановка `CompanionDecisionLoop`, очистка `CompanionFollow`, `CompanionTasks` и `CompanionPermissions` при выгрузке мира/мода.
- `Infra/AgentNetwork.cs` — интегрирована серверно-авторитетная проверка прав и расширена команда `/ai` (`list`, `bind`, `unbind`, `follow`, `assist`, `task`, `stay`, `pause`, `resume`, `stop`, `status`, `tasks`, `permissions`, `allow`, `deny`, `start`, `fight`, `goto`, `rules`), включая поддержку одиночной игры.

## Что проверено
- Полный аудит `client.log` и `server.log`.
- Проверка всех 12 новых и изменённых C#-файлов Python-валидатором: баланс скобок `{ }`, `( )`, `[ ]`, отсутствие `TODO`, `NotImplementedException` и пустых `catch` в новых модулях — `0` ошибок.
- Проверка всех 15 параметров по умолчанию в `Infra/Config.cs` — `PASS`.

## Ограничения проверки и сборки
- **Сборка `.tmod` не выполнена в этой среде**, так как в Linux-песочнице отсутствует `.NET 8 SDK` (`dotnet: command not found`) и `tModLoader`, а загрузка пакетов отключена.
- Старый `.tmod` не выдаётся за новую сборку. Собрать актуальный `.tmod` нужно локально на Windows в tModLoader (`Mod Sources -> TerraBlind -> Build + Reload`).
- В предоставленном `server.log` зафиксирован запуск **Forecast worker** (`Forecast v0.1`, флаг `-vanillaforecastport 63514`), а не загрузка `TerraBlind` на выделенном сервере. Ошибка `System.IO.IOException: Неверный дескриптор` относится к `ConsolePal.Clear()` в headless-режиме и не связана с Jint `ExecutionCanceledException`.
