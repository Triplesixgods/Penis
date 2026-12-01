# Universal Item Editor 0.1.0

Мод для локального сервера LocalExile **v0.7.1-beta**. Клиентская часть рассчитана на **ClientExtender 1.3.0** и Path of Exile **3.29.3c / 3.29.3d**. Устанавливайте мод в отдельную игровую папку LocalExile. Все подключённые к этому серверу игроки с установленной клиентской частью могут редактировать предметы в собственных поддерживаемых контейнерах.

## Установка

1. Подготовьте LocalExile v0.7.1-beta с совместимым клиентом и игровыми данными. Установите и включите ClientExtender 1.3.0 через настройки workspace в Waypoint. После этого остановите игру и локальный сервер. [LocalExile v0.7.1-beta](https://github.com/LocalExile/LocalExile/releases/tag/v0.7.1-beta) · [ClientExtender 1.3.0](https://github.com/LocalExile/LocalExile-ClientExtender/releases/tag/1.3.0) · [Руководство Waypoint](https://github.com/LocalExile/Waypoint/blob/328a41e/docs/launcher.md)
2. Распакуйте `UniversalItemEditor-0.1.0.zip` в корень workspace. Серверный файл окажется в `Mods/Binaries/universal-item-editor/universal-item-editor.dll`, клиентский в `Client/Mods/universal-item-editor/universal-item-editor.Client.dll`.
3. Запустите сервер и игру из Waypoint. Войдите персонажем и наведите курсор на предмет в сумке или личном сундуке. Нажмите **Ctrl+Alt+I**. Эта же комбинация закрывает окно. Ввод текста и занятый курсор блокируют открытие.
4. При первой загрузке мод создаёт `Client/Mods/universal-item-editor/hotkey.json`. Для переназначения замените строку в файле, например на `"Alt+F9"`, затем перезапустите клиент.

## Редактирование

- **Compatible Mods** показывает естественные аффиксы по пулу базы, item level и influences, с проверкой конфликтов семейств, а также применимые implicits, cluster enchantments и исходные модификаторы. **All Mods** ищет по всему серверному каталогу Mods.dat. Поиск понимает название, ID модификатора и ID его параметров.
- **Use selected** добавляет модификатор. Выберите строку в центре, чтобы изменить значения, категорию и порядок, удалить или продублировать модификатор. Диапазон Tier используется для исходного значения. Поля принимают весь диапазон знакового 32-битного целого.
- Редактируются кастомное название, редкость, item level, требуемый уровень, quality, общий roll защиты, сокеты, связи, influences, идентификация, corruption, mirrored, split и synthesised. Пустое поле требуемого уровня включает расчёт по правилам LocalExile. В раскладке сокетов `1-2 3` первый красный сокет связан со вторым зелёным, третий синий стоит отдельно. Цвета 4, 5 и 6 обозначают белый, Abyss и Delve.
- Вкладка **Mods / Bases** переключает каталог. Замена базы доступна в сумке у предметов одинакового класса, размера и набора компонентов. Исходная база Unique сохраняется. Ограничения специфических вкладок сундука проверяются отдельно.
- **Apply** сохраняет предмет и отправляет штатное обновление инвентаря. **Undo**, **Redo**, **Reset** и **Cancel** действуют на черновик. При отклонении сохранения можно исправить черновик и повторить запрос. Если предмет изменился или переместился, откройте его заново. Резервные снимки предметов лежат в `data/mods/universal-item-editor/backups/`.

## Ограничения

- Нативные Armor, Evasion и Energy Shield берутся из диапазонов таблицы базы с одним общим roll. Требования Strength, Dexterity и Intelligence, исходный урон оружия, базовая скорость, крит и блок также задаются таблицами. Персональные абсолютные overrides этих величин в редакторе отсутствуют. Можно менять эффективные значения через существующие локальные модификаторы там, где соответствующий компонент предмета обрабатывает их. Для базы без Armour-компонента редактор его не добавляет.
- Mod-строка передаётся по 16-битному ID. При совпадении ID между строками сериализуется только определение, на которое указывает клиентский ID. Другую строку редактор помечает как непередаваемую. На раздел приходится до 255 модификаторов, а ServerBridge ограничивает размер одного сообщения. Размещение и эффект модификатора в игре зависят от компонентов предмета, раздела и игровой логики. Пул Compatible охватывает описанные источники и не воспроизводит все правила всех систем крафта.
- В правой панели показаны редкость, имя, сокеты, рассчитанные LocalExile требования и характеристики, а также названия модификаторов и их значения. Формулировки и верстка штатного тултипа воспроизведены частично. Изменения экипированных предметов, гильдейского сундука и ячеек торговых интерфейсов не поддерживаются.
- Сценарии с реальными Watcher's Eye, Forbidden Flame/Flesh, Timeless и Cluster Jewels требуют проверки в игре. При редактировании Unique сервер сохраняет исходную запись с изменёнными полями.

## Сборка

Нужны PowerShell и .NET 10 SDK. Клонируйте LocalExile на теге `v0.7.1-beta` и ClientExtender на теге `1.3.0`.

```powershell
./build.ps1 -LocalExileRoot C:/src/LocalExile -ClientExtenderRoot C:/src/LocalExile-ClientExtender
$env:Game_SQL_DIR = 'C:/src/LocalExile/sql'
dotnet run --project Tests/UniversalItemEditor.Tests.csproj -c Release "-p:LocalExileRoot=C:/src/LocalExile" "-p:ClientExtenderRoot=C:/src/LocalExile-ClientExtender" -- (Get-Location).Path
```

Файл `out/UniversalItemEditor-0.1.0.zip` содержит две части мода и зависимости ServerBridge. Сам ClientExtender устанавливается отдельно. Менеджер пакетов LocalExile загружает серверную часть по `IMod`. Клиентская часть регистрирует хоткей и подписки в SDK, снимая их при выгрузке.

## Архитектура

В Waypoint Item Crafter файл спецификации идёт в Waypoint Tools, где `ItemCrafter.Build` создаёт предмет для выдачи. Редактор вызывает `PlayerInventories.Change` или `AccountStash.Change` через одну транзакцию `Saves.Atomically`. Он проверяет ожидаемый контейнер, ячейку, ID и версию исходной записи. Снимок сохраняется до замены, а `Saves.FlushSession` завершает запись до подтверждения. [Waypoint Item Crafter](https://github.com/LocalExile/Waypoint/blob/328a41e/src/Waypoint/ItemCrafterWindow.xaml.cs) · [Waypoint Tools](https://github.com/LocalExile/LocalExile-Mods/blob/04052c0/mods/waypoint-tools/WaypointToolsMod.cs) · [ItemCrafter v0.7.1-beta](https://github.com/LocalExile/LocalExile/blob/v0.7.1-beta/src/GameServer.Gateway/Item/ItemCrafter.cs)

`ItemModsWire` добавляет данные в предусмотренные клиентским форматом места, а `ItemExtraMods` участвует в расчёте свойств и сериализации дополнительных модификаторов. `CurrencyUse` и `CurrencyCrafted` относятся к применению валюты. Редактор записывает `Item.Mods` напрямую через API контейнера, а существующие обработчики продолжают участвовать в нативной сериализации. [GameEvents v0.7.1-beta](https://github.com/LocalExile/LocalExile/blob/v0.7.1-beta/src/GameServer.Gateway/Modding/GameEvents.cs) · [MagicProperties v0.7.1-beta](https://github.com/LocalExile/LocalExile/blob/v0.7.1-beta/src/GameServer.Core/Protocol/Instance/MagicProperties.cs)

Связку ClientExtender обеспечивают типизированные сообщения ServerBridge. Наведение и фокус определяет клиентский SDK. Сервер сам разрешает полученный адрес в инвентаре текущего персонажа. [Input и Hover](https://github.com/LocalExile/LocalExile-ClientExtender/blob/1.3.0/docs/guides/input-hover-pregame.md) · [ServerBridge](https://github.com/LocalExile/LocalExile-ClientExtender/blob/1.3.0/docs/guides/server-bridge.md)
