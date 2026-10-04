-- Происхождение тестовых характеристик хранится отдельно от исходных JSON.
CREATE TABLE catalog_characteristics (
 kind text NOT NULL,
 catalog_id integer NOT NULL,
 payload jsonb NOT NULL,
 PRIMARY KEY(kind,catalog_id)
);
