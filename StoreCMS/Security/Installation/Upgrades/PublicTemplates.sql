CREATE TABLE public."ProductBlock" (
    "ID" integer NOT NULL PRIMARY KEY CHECK ("ID" = 0),
    "TemplateSource" text NOT NULL
);

INSERT INTO public."__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261228120000_PublicTemplates', '10.0.13');
