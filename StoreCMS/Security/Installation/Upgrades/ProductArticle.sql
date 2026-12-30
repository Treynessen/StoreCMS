ALTER TABLE public."ProductPages" ADD COLUMN "Article" text;

INSERT INTO public."__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261228130000_ProductArticle', '10.0.13');
