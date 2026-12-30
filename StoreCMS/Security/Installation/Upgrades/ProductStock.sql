ALTER TABLE public."ProductPages" ADD COLUMN "InStock" boolean NOT NULL DEFAULT true;

INSERT INTO public."__EFMigrationsHistory" ("MigrationId", "ProductVersion")
VALUES ('20261229130000_ProductStock', '10.0.13');
