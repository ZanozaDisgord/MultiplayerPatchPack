# Сборник патчей Multiplayer

Один мод для RimWorld 1.7 и Colony Together. Включает MapSimLod, заброшенные колонии, RimParallel, паузу отключившейся колонии, личные квесты и настройку таймера автосохранения хоста. Патчи Isekai Dungeons, Mana Odyssey и Prepare Carefully Expanded загружаются при наличии соответствующего мода.

Для установки и перехода с прежней сборки используйте [инструкцию](MIGRATION.md). Хосту и гостям нужна одинаковая сборка.

## Сборка

Нужны PowerShell и .NET SDK 10. Укажите пути к трём DLL из своих установленных модов. Скрипт собирает ZIP в `artifacts` и проверяет его содержимое перед упаковкой.

```powershell
./Build.ps1 -MultiplayerApi 'path/to/RimworldMultiplayer.Api.v11.dll' `
    -ManaOdysseyAssembly 'path/to/AManaOdyssey.dll' `
    -PrepareCarefullyAssembly 'path/to/EdBPrepareCarefully.dll'
```

Для запуска базовых функций нужны Harmony и Colony Together. Сборка полного ZIP требует DLL двух интеграций для компиляции. В архив входит только API Colony Together и восемь сборок проекта.

Лицензия MIT. Авторы и сведения о зависимостях перечислены в [NOTICE](NOTICE).
