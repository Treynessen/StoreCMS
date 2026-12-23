-- [Комментарий ИИ-агента]: Запускать через psql при остановленной CMS после проверки старого профиля E17 и резервной копии БД и файлов.
\set ON_ERROR_STOP on

BEGIN;
SET LOCAL search_path = pg_catalog, public;
SET LOCAL lock_timeout = '5s';
SET LOCAL statement_timeout = '30s';
SELECT set_config('storecms.expected_database', :'expected_database', true);

DO $upgrade$
DECLARE
    target_oid oid;
BEGIN
    IF current_database() <> current_setting('storecms.expected_database')
       OR current_setting('server_version_num')::integer / 10000 <> 18 THEN
        RAISE EXCEPTION 'Имя базы или версия PostgreSQL не соответствует цели обновления.';
    END IF;

    SELECT oid INTO target_oid FROM pg_database
    WHERE datname = current_database()
      AND datdba = (SELECT oid FROM pg_roles WHERE rolname = current_user);
    IF target_oid IS NULL
       OR shobj_description(target_oid, 'pg_database') IS DISTINCT FROM 'StoreCMS:E17a:completed:v1' THEN
        RAISE EXCEPTION 'Требуется владелец подтверждённой установленной базы StoreCMS E17.';
    END IF;

    IF NOT pg_try_advisory_xact_lock(1396919635, 1229867348) THEN
        RAISE EXCEPTION 'Установка StoreCMS занята.';
    END IF;
END
$upgrade$;

LOCK TABLE public."Images", public."SecurityInstallation", public."UserTypes",
    public."Users", public."__EFMigrationsHistory" IN ACCESS EXCLUSIVE MODE;

DO $upgrade$
BEGIN
    IF (SELECT count(*) FROM public."__EFMigrationsHistory") <> 2
       OR (SELECT count(*) FROM public."__EFMigrationsHistory"
           WHERE "ProductVersion" = '10.0.13' AND "MigrationId" IN
               ('20261021152323_InitialPostgreSql', '20261024181344_SystemInstallationIdentity')) <> 2 THEN
        RAISE EXCEPTION 'История миграций старой схемы StoreCMS E17 не совпадает.';
    END IF;

    IF (SELECT count(*) FROM public."SecurityInstallation") <> 1
       OR NOT EXISTS (
           SELECT FROM public."SecurityInstallation" AS marker
           JOIN public."Users" AS account ON account."ID" = marker."SystemUserId"
           JOIN public."UserTypes" AS role ON role."ID" = marker."SystemUserTypeId"
               AND role."ID" = account."UserTypeID"
           WHERE marker."ID" = 0 AND marker."SchemaVersion" = 3
               AND marker."LegacyPasswordResetCompleted"
               AND role."Name" = 'Admin' AND role."AccessLevel" = 5) THEN
        RAISE EXCEPTION 'Маркер и системная пара старой установки StoreCMS E17 не подтверждены.';
    END IF;
END
$upgrade$;

DROP TABLE public."Images" RESTRICT;
INSERT INTO public."__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261223120000_RemoveImages', '10.0.13');

COMMIT;
