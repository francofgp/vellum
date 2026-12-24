(() => {
  "use strict";

  const state = {
    offset: 0,
    limit: 20,
    lastQuery: null
  };

  const els = {
    headerStatus: document.getElementById("header-status"),
    notification: document.getElementById("notification"),
    searchForm: document.getElementById("search-form"),
    searchQ: document.getElementById("search-q"),
    searchAuthor: document.getElementById("search-author"),
    searchTitle: document.getElementById("search-title"),
    searchCatalog: document.getElementById("search-catalog"),
    searchLimit: document.getElementById("search-limit"),
    searchClear: document.getElementById("search-clear"),
    searchSummary: document.getElementById("search-summary"),
    resultsContainer: document.getElementById("results-container"),
    resultsBody: document.getElementById("results-body"),
    pagerPrev: document.getElementById("pager-prev"),
    pagerNext: document.getElementById("pager-next"),
    pagerInfo: document.getElementById("pager-info"),
    catalogsBody: document.getElementById("catalogs-body"),
    statusBody: document.getElementById("status-body"),
    directForm: document.getElementById("direct-retrieve-form"),
    retrieveMode: document.getElementById("retrieve-mode"),
    retrieveIdentifier: document.getElementById("retrieve-identifier"),
    retrieveManifest: document.getElementById("retrieve-manifest"),
    retrieveFile: document.getElementById("retrieve-file"),
    retrieveHash: document.getElementById("retrieve-hash"),
    retrievePeers: document.getElementById("retrieve-peers"),
    retrieveForce: document.getElementById("retrieve-force"),
    btManifestGroup: document.getElementById("bt-manifest-group"),
    btFileGroup: document.getElementById("bt-file-group"),
    btHashGroup: document.getElementById("bt-hash-group"),
    btPrivacyGroup: document.getElementById("bt-privacy-group")
  };

  function clearChildren(node) {
    while (node.firstChild) {
      node.removeChild(node.firstChild);
    }
  }

  function makeEl(tag, text, className) {
    const el = document.createElement(tag);
    if (text !== undefined && text !== null) {
      el.textContent = String(text);
    }
    if (className) {
      el.className = className;
    }
    return el;
  }

  function formatBytes(bytes) {
    if (bytes === null || bytes === undefined) {
      return "—";
    }
    const units = ["B", "KiB", "MiB", "GiB", "TiB"];
    let value = Number(bytes);
    let idx = 0;
    while (value >= 1024 && idx < units.length - 1) {
      value /= 1024;
      idx += 1;
    }
    return `${idx === 0 ? value.toFixed(0) : value.toFixed(2)} ${units[idx]}`;
  }

  function showNotification(message, kind) {
    clearChildren(els.notification);
    els.notification.className = "vellum-banner";
    if (kind === "error") {
      els.notification.classList.add("vellum-banner-error");
    } else if (kind === "ok") {
      els.notification.classList.add("vellum-banner-ok");
    }
    els.notification.appendChild(makeEl("div", message));
  }

  function hideNotification() {
    els.notification.className = "vellum-banner vellum-hidden";
    clearChildren(els.notification);
  }

  function extractLinkedManifest(metadataJson) {
    if (!metadataJson) {
      return null;
    }
    try {
      const parsed = JSON.parse(metadataJson);
      if (!parsed || typeof parsed !== "object") {
        return null;
      }
      const lower = {};
      for (const [k, v] of Object.entries(parsed)) {
        lower[k.toLowerCase()] = v;
      }
      const manifest = lower.manifest || lower.manifest_path || lower.torrent || lower.magnet || null;
      const infoHash = lower.info_hash || lower.infohash || null;
      if (!manifest && !infoHash) {
        return null;
      }
      return { manifest, infoHash };
    } catch {
      return null;
    }
  }

  async function apiGet(path) {
    const resp = await fetch(path, {
      method: "GET",
      headers: { Accept: "application/json" }
    });
    const data = await resp.json();
    if (!resp.ok) {
      throw new Error(data.error || `HTTP ${resp.status}`);
    }
    return data;
  }

  async function apiPostRetrieve(payload) {
    const resp = await fetch("/api/retrieve", {
      method: "POST",
      headers: {
        "Content-Type": "application/json",
        Accept: "application/json"
      },
      body: JSON.stringify(payload)
    });
    const data = await resp.json();
    if (!resp.ok) {
      throw new Error(data.error || `HTTP ${resp.status}`);
    }
    return data;
  }

  function renderStatus(status) {
    clearChildren(els.headerStatus);
    const healthBadge = makeEl(
      "span",
      status.healthy ? "Healthy" : "Degraded",
      `vellum-badge ${status.healthy ? "vellum-badge-ok" : "vellum-badge-warn"}`
    );
    const countBadge = makeEl(
      "span",
      `${status.catalog_count} Catalog(s) · ${status.total_works.toLocaleString()} Works`,
      "vellum-badge"
    );
    els.headerStatus.appendChild(healthBadge);
    els.headerStatus.appendChild(countBadge);

    clearChildren(els.statusBody);
    const rows = [
      ["Status", status.healthy ? "Healthy" : "Unhealthy"],
      ["Bound URL", status.bound_url],
      ["Library Directory", status.library_directory],
      ["Output Directory", status.output_directory],
      ["SQLite FTS5", status.sqlite_version ? `${status.sqlite_version} (FTS5 ${status.fts5_available ? "enabled" : "unavailable"})` : "unavailable"],
      ["Catalogs / Works", `${status.catalog_count} Catalog(s), ${status.total_works.toLocaleString()} Works (${formatBytes(status.total_size_bytes)})`],
      ["Free Disk Space", formatBytes(status.available_disk_bytes)],
      ["Runtime", `${status.runtime_version} — ${status.operating_system}`]
    ];

    for (const [label, value] of rows) {
      const tr = document.createElement("tr");
      tr.appendChild(makeEl("th", label));
      tr.appendChild(makeEl("td", value));
      els.statusBody.appendChild(tr);
    }
  }

  function renderCatalogs(listResult) {
    const selectedBefore = els.searchCatalog.value || "all";
    clearChildren(els.searchCatalog);
    els.searchCatalog.appendChild(new Option("All Catalogs", "all"));
    for (const cat of listResult.catalogs) {
      els.searchCatalog.appendChild(new Option(`${cat.name} (${cat.work_count.toLocaleString()})`, cat.name));
    }
    els.searchCatalog.value = selectedBefore;
    if (!els.searchCatalog.value) {
      els.searchCatalog.value = "all";
    }

    clearChildren(els.catalogsBody);
    if (!listResult.catalogs.length) {
      const tr = document.createElement("tr");
      const td = makeEl("td", "No local Catalogs yet. Import one via 'vellum catalog import' or 'vellum catalog build arxiv'.");
      td.colSpan = 5;
      tr.appendChild(td);
      els.catalogsBody.appendChild(tr);
      return;
    }

    for (const cat of listResult.catalogs) {
      const tr = document.createElement("tr");
      tr.appendChild(makeEl("td", cat.name));
      tr.appendChild(makeEl("td", cat.provider));
      tr.appendChild(makeEl("td", cat.work_count.toLocaleString()));
      tr.appendChild(makeEl("td", formatBytes(cat.size_bytes)));
      tr.appendChild(makeEl("td", cat.built_at_utc ? new Date(cat.built_at_utc).toISOString() : "—"));
      els.catalogsBody.appendChild(tr);
    }
  }

  async function triggerRetrieval(payload, button) {
    const originalText = button ? button.textContent : "";
    if (button) {
      button.disabled = true;
      button.textContent = "Retrieving...";
    }
    showNotification("Performing verified Artifact Retrieval...", "info");
    try {
      const res = await apiPostRetrieve(payload);
      showNotification(
        `Verified Artifact published (${res.provider}): ${res.artifact_path} (${formatBytes(res.size_bytes)}, SHA-256: ${res.sha256})`,
        "ok"
      );
    } catch (err) {
      showNotification(`Retrieval failed: ${err.message}`, "error");
    } finally {
      if (button) {
        button.disabled = false;
        button.textContent = originalText;
      }
    }
  }

  function renderResults(searchResult) {
    clearChildren(els.resultsBody);
    els.resultsContainer.classList.remove("vellum-hidden");

    const modeHint = searchResult.searched_catalogs.length
      ? `across ${searchResult.searched_catalogs.join(", ")}`
      : "(no local Catalogs)";
    els.searchSummary.textContent = `Returned ${searchResult.total_returned} Work(s) ${modeHint}`;

    if (!searchResult.hits.length) {
      const tr = document.createElement("tr");
      const td = makeEl("td", "No matching Works found in local Catalogs.");
      td.colSpan = 6;
      tr.appendChild(td);
      els.resultsBody.appendChild(tr);
    } else {
      for (const hit of searchResult.hits) {
        const tr = document.createElement("tr");

        const titleCell = document.createElement("td");
        titleCell.appendChild(makeEl("strong", hit.title));
        const metaLine = document.createElement("div");
        metaLine.className = "vellum-meta";
        if (hit.format) {
          metaLine.appendChild(makeEl("span", hit.format, "vellum-badge"));
        }
        if (hit.language) {
          metaLine.appendChild(makeEl("span", hit.language, "vellum-badge"));
        }
        metaLine.appendChild(makeEl("span", hit.match_mode, "vellum-badge"));
        titleCell.appendChild(metaLine);
        tr.appendChild(titleCell);

        tr.appendChild(makeEl("td", hit.authors || "—"));
        tr.appendChild(makeEl("td", hit.year !== null && hit.year !== undefined ? String(hit.year) : "—"));
        tr.appendChild(makeEl("td", hit.catalog));

        const idCell = document.createElement("td");
        const ids = [];
        if (hit.doi) ids.push(`DOI: ${hit.doi}`);
        if (hit.isbn) ids.push(`ISBN: ${hit.isbn}`);
        if (hit.external_id) ids.push(`ID: ${hit.external_id}`);
        if (hit.content_hash) ids.push(`Hash: ${hit.content_hash.slice(0, 16)}...`);
        idCell.appendChild(makeEl("div", ids.length ? ids.join(" · ") : "—", "vellum-meta"));
        tr.appendChild(idCell);

        const actionCell = document.createElement("td");
        let hasAction = false;
        if (hit.doi) {
          hasAction = true;
          const oaBtn = makeEl("button", "Retrieve OA PDF", "vellum-btn-small");
          oaBtn.type = "button";
          oaBtn.addEventListener("click", () => {
            triggerRetrieval({ mode: "oa", identifier: hit.doi }, oaBtn);
          });
          actionCell.appendChild(oaBtn);
        }

        const linked = extractLinkedManifest(hit.metadata_json);
        const preferredId = hit.external_id || hit.doi || hit.isbn || hit.content_hash;
        if (linked && preferredId) {
          hasAction = true;
          const btBtn = makeEl("button", "Retrieve BitTorrent", "vellum-btn-small");
          btBtn.type = "button";
          btBtn.addEventListener("click", () => {
            const ok = window.confirm(
              "Connecting to BitTorrent swarms exposes your public IP address to trackers and peers. Proceed with selective Retrieval?"
            );
            if (!ok) {
              return;
            }
            triggerRetrieval({ mode: "bittorrent", identifier: preferredId, peers: true }, btBtn);
          });
          actionCell.appendChild(btBtn);
        }

        if (!hasAction) {
          actionCell.appendChild(makeEl("span", "No linked Artifact", "vellum-meta"));
        }
        tr.appendChild(actionCell);
        els.resultsBody.appendChild(tr);
      }
    }

    els.pagerPrev.disabled = state.offset <= 0;
    els.pagerNext.disabled = searchResult.hits.length < state.limit;
    els.pagerInfo.textContent = `Offset ${state.offset} · Limit ${state.limit}`;
  }

  async function executeSearch(offset) {
    hideNotification();
    const q = els.searchQ.value.trim();
    const author = els.searchAuthor.value.trim();
    const title = els.searchTitle.value.trim();
    const catalog = els.searchCatalog.value || "all";
    const limit = Number(els.searchLimit.value) || 20;

    if (!q && !author && !title) {
      showNotification("Enter a query or at least one filter (Author or Title).", "error");
      return;
    }

    state.offset = Math.max(0, offset);
    state.limit = limit;

    const params = new URLSearchParams();
    if (q) params.set("q", q);
    if (author) params.set("author", author);
    if (title) params.set("title", title);
    params.set("catalog", catalog);
    params.set("limit", String(limit));
    params.set("offset", String(state.offset));

    try {
      const result = await apiGet(`/api/search?${params.toString()}`);
      renderResults(result);
    } catch (err) {
      showNotification(`Search failed: ${err.message}`, "error");
    }
  }

  function updateDirectFormVisibility() {
    const isBt = els.retrieveMode.value === "bittorrent";
    els.btManifestGroup.classList.toggle("vellum-hidden", !isBt);
    els.btFileGroup.classList.toggle("vellum-hidden", !isBt);
    els.btHashGroup.classList.toggle("vellum-hidden", !isBt);
    els.btPrivacyGroup.classList.toggle("vellum-hidden", !isBt);
  }

  els.searchForm.addEventListener("submit", (evt) => {
    evt.preventDefault();
    executeSearch(0);
  });

  els.searchClear.addEventListener("click", () => {
    els.searchQ.value = "";
    els.searchAuthor.value = "";
    els.searchTitle.value = "";
    els.searchCatalog.value = "all";
    els.searchSummary.textContent = "";
    els.resultsContainer.classList.add("vellum-hidden");
    hideNotification();
  });

  els.pagerPrev.addEventListener("click", () => {
    executeSearch(Math.max(0, state.offset - state.limit));
  });

  els.pagerNext.addEventListener("click", () => {
    executeSearch(state.offset + state.limit);
  });

  els.retrieveMode.addEventListener("change", updateDirectFormVisibility);

  els.directForm.addEventListener("submit", (evt) => {
    evt.preventDefault();
    const mode = els.retrieveMode.value;
    const payload = {
      mode,
      identifier: els.retrieveIdentifier.value.trim() || null,
      force: els.retrieveForce.checked
    };

    if (mode === "bittorrent") {
      if (!els.retrievePeers.checked) {
        showNotification("Confirm the BitTorrent public IP privacy notice before starting peer-to-peer Retrieval.", "error");
        return;
      }
      payload.peers = true;
      payload.manifest = els.retrieveManifest.value.trim() || null;
      payload.file = els.retrieveFile.value.trim() || null;
      payload.expected_hash = els.retrieveHash.value.trim() || null;
    }

    const submitBtn = document.getElementById("direct-retrieve-submit");
    triggerRetrieval(payload, submitBtn);
  });

  async function bootstrap() {
    updateDirectFormVisibility();
    try {
      const [status, catalogs] = await Promise.all([
        apiGet("/api/status"),
        apiGet("/api/catalogs")
      ]);
      renderStatus(status);
      renderCatalogs(catalogs);
    } catch (err) {
      showNotification(`Failed to load local Vellum status: ${err.message}`, "error");
    }
  }

  bootstrap();
})();
