# Vellum

Vellum is an offline-first bibliographic search and file retrieval domain for indexing local book and paper collections and explicitly fetching verified files on demand.

## Language

**Work**:
A book, paper, or document described by bibliographic metadata such as title, authors, publication year, and external identifiers.
_Avoid_: item, entry, book, document, record

**Catalog**:
A searchable local store of Works built from a single upstream dataset.
_Avoid_: index, database, source, collection

**Catalog Provider**:
A pluggable definition that ingests an upstream dataset into a Catalog and executes queries against it.
_Avoid_: plugin, connector, module, adapter

**Identifier**:
A canonical external key that locates a Work or file across Catalogs, such as a DOI, ISBN, arXiv ID, or content hash.
_Avoid_: key, id, code, ref

**Manifest**:
A verified torrent descriptor carrying a release infohash and its ordered list of file entries.
_Avoid_: torrent file, metadata, descriptor

**Artifact**:
A concrete downloadable file (such as a PDF or EPUB) corresponding to a Work, verified for integrity before publication.
_Avoid_: payload, download, blob, binary

**Retrieval**:
The explicit, user-initiated operation of fetching an Artifact (via Open Access HTTPS or selective BitTorrent) and validating its integrity before saving it.
_Avoid_: fetch, download, pull, sync

**Library Directory**:
The local directory where Vellum stores built Catalogs, cached Manifests, configuration, and write locks.
_Avoid_: workspace, home, data folder, cache
