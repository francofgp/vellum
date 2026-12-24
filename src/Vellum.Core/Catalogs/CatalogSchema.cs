namespace Vellum.Core.Catalogs;

public static class CatalogSchema
{
    public const string CurrentSchemaVersion = "1";

    public const string MetaKeySchemaVersion = "schema_version";
    public const string MetaKeyProvider = "provider";
    public const string MetaKeyBuiltAt = "built_at";
    public const string MetaKeyWorkCount = "work_count";
    public const string MetaKeySourceSha256 = "source_sha256";

    public const string CreateTablesSql =
        """
        CREATE TABLE catalog_meta (
            key   TEXT PRIMARY KEY,
            value TEXT NOT NULL
        );

        CREATE TABLE works (
            id            INTEGER PRIMARY KEY,
            external_id   TEXT,
            title         TEXT NOT NULL,
            authors       TEXT,
            year          INTEGER,
            language      TEXT,
            format        TEXT,
            doi           TEXT,
            isbn          TEXT,
            content_hash  TEXT,
            metadata_json TEXT
        );

        CREATE VIRTUAL TABLE works_fts USING fts5(
            title,
            authors,
            content='works',
            content_rowid='id',
            tokenize='unicode61 remove_diacritics 2'
        );
        """;

    public const string CreateIndexesSql =
        """
        CREATE INDEX idx_works_doi          ON works(doi)          WHERE doi IS NOT NULL;
        CREATE INDEX idx_works_isbn         ON works(isbn)         WHERE isbn IS NOT NULL;
        CREATE INDEX idx_works_content_hash ON works(content_hash) WHERE content_hash IS NOT NULL;
        CREATE INDEX idx_works_external_id  ON works(external_id)  WHERE external_id IS NOT NULL;
        """;

    public const string RebuildFtsSql = "INSERT INTO works_fts(works_fts) VALUES('rebuild');";
    public const string IntegrityCheckFtsSql = "INSERT INTO works_fts(works_fts) VALUES('integrity-check');";
}
