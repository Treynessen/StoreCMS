# Unit StoreCMS и восстановление после остановки PostgreSQL

Готовый [образец unit](storecms.service) использует локальный PostgreSQL 18
и публикует HTTP только на loopback для обратного прокси. Перед установкой
сверьте пользователя, путь публикации, HTTP-порт и имя кластера с выбранной
установкой. Создайте каталоги из `ReadWritePaths` и предоставьте службе
права записи в них. HTTPS настраивается на обратном прокси.

## Запуск с управляемым перезапуском

Опубликуйте оба проекта в один новый каталог из корня изолированного checkout.
Для примера используется framework-dependent публикация с установленным ASP.NET Core Runtime 10.

```sh
dotnet restore StoreCMS/StoreCMS.csproj --locked-mode -p:RuntimeIdentifiers=linux-x64 -p:UseAppHost=false
dotnet publish StoreCMS/StoreCMS.csproj -c Release -r linux-x64 --no-restore --self-contained false -p:UseAppHost=false -o ./publish
dotnet publish StoreCMS.Supervisor/StoreCMS.Supervisor.csproj -c Release -o ./publish
cp -a StoreCMS/Storage ./publish/
```

Для ручного запуска из каталога публикации используйте
`dotnet StoreCMS.Supervisor.dll`. Все аргументы после имени DLL передаются рабочему
процессу. В интерактивной консоли остановите родителя через Ctrl+C. Команда
`dotnet StoreCMS.dll` по-прежнему запускает CMS напрямую.

В unit служба запускает `StoreCMS.Supervisor.dll` с прежним рабочим каталогом
и настройками CMS. `KillMode=mixed` направляет SIGTERM родителю. Он закрывает
управляющий канал и ждёт завершения worker до 75 секунд. `TimeoutStopSec=90s`
оставляет systemd время на аварийное завершение процессов службы. При
аварии worker родитель передаёт код выхода systemd, который сохраняет
действующий интервал восстановления `RestartSec=10s`. При внутреннем
перезапуске PID родителя сохраняется.

## Зависимость от PostgreSQL

При обновлении существующего unit-файла StoreCMS замените обязательную зависимость от локального
кластера PostgreSQL на мягкую, сохранив порядок запуска. Используйте имя
кластера, выбранного для установки.

```diff
 [Unit]
-Requires=postgresql@18-main.service
+Wants=postgresql@18-main.service
 After=postgresql@18-main.service

 [Service]
-Restart=on-abnormal
-RestartSec=5s
+Restart=always
+RestartSec=10s
```

`Wants` запускает кластер вместе с CMS, а `After` задаёт очерёдность.
При отдельном stop/restart PostgreSQL CMS продолжает работать и после
возвращения БД использует новые подключения. `Restart=always` покрывает
самостоятельный выход CMS, включая код 0 и ошибку startup, пока кластер
недоступен. Явный `systemctl stop` для CMS останавливает службу.

Удалите `Requires` из полного unit-файла. Проверьте эффективные зависимости
командой `systemctl show -p Wants -p Requires -p After -p PartOf ИМЯ.service`.
Сохраните действующие параметры HTTPS, пользователя и ограничения записи.
В `ReadWritePaths` оставьте `Storage` целиком как одну точку монтирования
для каталогов товаров и `Storage/.product-deletions`.

Если прокси раздаёт `Storage` напрямую, запретите выдачу staging до
общего правила раздачи. Для Nginx добавьте в соответствующий server:

```nginx
location = /.product-deletions { return 404; }
location ^~ /.product-deletions/ { return 404; }
```

Для старого `App_Data/product-deletions` проверьте каждый оставшийся набор
по ID в согласованной БД при остановленных записях. Если строка существует
и исходный каталог отсутствует, подтвердите принадлежность набора и
восстановите его с проверкой файлов до удаления резервной копии. При
коллизии, неизвестном исходе COMMIT или несогласованности сохраните обе
копии и разберите состояние вручную.

## Обновление технического логирования

При обновлении production до Release-14A обновите согласованный набор
`StoreCMS.dll`, `StoreCMS.pdb`, `StoreCMS.deps.json` и библиотек Serilog
из одной проверенной публикации. Предоставьте пользователю службы запись
в `App_Data/logs`. Технический JSONL и пользовательский архив в `Logs`
должны быть недоступны через HTTP.

Проверьте физические CSHTML из свежего снимка production. Обновлённый
генератор действует при формировании новых вставок. Если в существующих
шаблонах или чанках остались сгенерированные вызовы `Html.PartialAsync`
с пустым `catch`, точечно адаптируйте однозначно распознанные блоки к
`Treynessen.TemplatesManagement.RazorDiagnostics`. Сохраните путь
частичного представления, модель и окружающую разметку. Сверьте diff
с резервной копией, проверьте компиляцию и отрисовку представлений.
Пользовательские CSHTML сохраняйте в файловой системе без регенерации из БД.

Храните резерв изменённых CSHTML вместе с прежними бинарниками. При откате
восстановите согласованный комплект и сохраните накопленный JSONL.
