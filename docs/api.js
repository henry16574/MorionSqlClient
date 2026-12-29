(() => {
  "use strict";

  const DATA = window.MORION_API_DATA;
  if (!DATA) return;

  const NS_INFO = {
    "Microsoft.Data": {
      en: "Shared ADO.NET data types including OperationAbortedException and SQL Server 2025 SqlDbTypeExtensions (Json, Vector).",
      zh: "共用 ADO.NET 資料型別，包含 OperationAbortedException 與 SQL Server 2025 SqlDbTypeExtensions（Json、Vector）。"
    },
    "Microsoft.Data.SqlClient": {
      en: "Core pure-managed SNI ADO.NET SQL Server provider: SqlConnection, SqlCommand, SqlDataReader, SqlTransaction, SqlBatch, SqlBulkCopy, SqlParameter, SqlVectorTypeSupport, and authentication providers.",
      zh: "核心純託管 SNI ADO.NET SQL Server 驅動：SqlConnection、SqlCommand、SqlDataReader、SqlTransaction、SqlBatch、SqlBulkCopy、SqlParameter、SqlVectorTypeSupport 與驗證提供者。"
    },
    "Microsoft.Data.SqlClient.DataClassification": {
      en: "SQL Server Data Discovery and Classification sensitivity metadata (SensitivityClassification, Label, InformationType, SensitivityProperty).",
      zh: "SQL Server 資料探索與敏感度分類中繼資料（SensitivityClassification、Label、InformationType、SensitivityProperty）。"
    },
    "Microsoft.Data.SqlClient.Server": {
      en: "SqlClient server-side structured parameter metadata (SqlDataRecord, SqlMetaData).",
      zh: "SqlClient 伺服器端結構化參數中繼資料（SqlDataRecord、SqlMetaData）。"
    },
    "Microsoft.Data.SqlTypes": {
      en: "SQL Server native types including SqlJson and SqlVector<T> (float & SIMD Half).",
      zh: "SQL Server 原生型別，包含 SqlJson 與 SqlVector<T>（float 與 SIMD Half）。"
    },
    "Microsoft.SqlServer.Server": {
      en: "UDT serialization contracts (IBinarySerialize, SqlUserDefinedTypeAttribute, Format) and SQL metadata attributes.",
      zh: "UDT 序列化契約（IBinarySerialize、SqlUserDefinedTypeAttribute、Format）與 SQL 中繼資料屬性。"
    },
    "Morion.SqlClient": {
      en: "Zero-reflection Interceptor Micro-ORM extensions (QueryAsync, QueryInto, QueryUnbufferedAsync, QueryAggregateAsync), SqlGridReader, SqlDynamicParameters, [SqlMap], [SqlRowSource], [SqlUdt], SqlUdtRegistry, SQL 2025 zero-alloc readers, and MorionSqlClientLogging.",
      zh: "零反射攔截器 Micro-ORM 擴充方法（QueryAsync、QueryInto、QueryUnbufferedAsync、QueryAggregateAsync）、SqlGridReader、SqlDynamicParameters、[SqlMap]、[SqlRowSource]、[SqlUdt]、SqlUdtRegistry、SQL 2025 零配置讀取與 MorionSqlClientLogging。"
    }
  };

  const PKG_SHORT_LABELS = {
    "Morion.SqlClient": "Morion.SqlClient"
  };

  const CORE_ENTRY_IDS = [
    "Microsoft.Data.SqlClient.SqlConnection",
    "Microsoft.Data.SqlClient.SqlCommand",
    "Microsoft.Data.SqlClient.SqlDataReader",
    "Microsoft.Data.SqlClient.SqlTransaction",
    "Microsoft.Data.SqlClient.SqlBatch",
    "Microsoft.Data.SqlClient.SqlBulkCopy",
    "Microsoft.Data.SqlClient.SqlConnectionStringBuilder",
    "Microsoft.Data.SqlClient.SqlParameter",
    "Morion.SqlClient.MorionSqlExtensions",
    "Morion.SqlClient.SqlGridReader",
    "Morion.SqlClient.SqlDynamicParameters",
    "Morion.SqlClient.SqlMapAttribute",
    "Morion.SqlClient.SqlRowSourceAttribute",
    "Morion.SqlClient.SqlUdtAttribute",
    "Morion.SqlClient.SqlUdtRegistry",
    "Morion.SqlClient.MorionSqlClientLogging",
    "Microsoft.Data.SqlTypes.SqlJson",
    "Microsoft.Data.SqlTypes.SqlVector<T>"
  ];

  const I18N = {
    en: {
      pageTitle: "API Reference — Morion SqlClient v1.0.3",
      "nav.overview": "Overview",
      "nav.tutorials": "Tutorials",
      "nav.benchmarks": "Benchmarks",
      "nav.apiRef": "API Reference",
      "search.placeholder": "Search types, methods... (/)",
      "sidebar.filterPlaceholder": "Filter namespaces or types...",
      "footer.copy": "Copyright (c) 2026 Morion Contributors · MITNC-1.0 License",
      "footer.readmeEn": "README (EN)",
      "footer.readmeZh": "README (繁中)",
      "overview.title": "Morion SqlClient API Reference",
      "overview.subtitle": "Auto-generated from compiled v1.0.3 Release assembly and XML docs for Morion.SqlClient (pure managed SNI, zero native runtime binaries).",
      "overview.kpiPkg": "NuGet Package",
      "overview.kpiNs": "Namespaces",
      "overview.kpiTypes": "Public Types",
      "overview.kpiMembers": "Public Members",
      "overview.kpiDll": "Release DLL Size",
      "overview.pkgHeading": "Release Assembly Footprint",
      "overview.pkgNote": "Pure-managed Release DLL size on disk (zero native SNI binaries required). Bundled Morion.SqlClient.SourceGen analyzer runs at compile time only.",
      "overview.coreHeading": "Core & Micro-ORM Entry Points",
      "overview.nsHeading": "Namespaces",
      "ns.types": "Types",
      "ns.typeCol": "Type",
      "ns.kindCol": "Kind",
      "ns.summaryCol": "Summary",
      "type.inherits": "Inherits:",
      "type.implements": "Implements:",
      "type.copyUsing": "Copy using",
      "type.copyDecl": "Copy Declaration",
      "type.memberFilter": "Filter members...",
      "sec.ctors": "Constructors",
      "sec.props": "Properties",
      "sec.methods": "Methods",
      "sec.events": "Events",
      "sec.fields": "Fields & Constants",
      "sec.enumValues": "Enum Members",
      "sec.all": "All",
      "common.copy": "Copy",
      "common.copied": "Copied!",
      "common.noSummary": "No XML summary provided.",
      "common.noMembers": "No matching members in this type.",
      "pkg.all": "All"
    },
    "zh-TW": {
      pageTitle: "API 文件 — Morion SqlClient v1.0.3",
      "nav.overview": "總覽首頁",
      "nav.tutorials": "教學與遷移",
      "nav.benchmarks": "效能基準",
      "nav.apiRef": "API 文件",
      "search.placeholder": "搜尋型別、方法、屬性... (/)",
      "sidebar.filterPlaceholder": "篩選命名空間或型別...",
      "footer.copy": "Copyright (c) 2026 Morion Contributors · MITNC-1.0 授權",
      "footer.readmeEn": "README（英文）",
      "footer.readmeZh": "README（繁中）",
      "overview.title": "Morion SqlClient API 參考文件",
      "overview.subtitle": "自 v1.0.3 Release 編譯組件與 XML 註解自動產生，完整涵蓋 Morion.SqlClient 所有公開型別與成員（純託管 SNI、零原生二進位檔）。",
      "overview.kpiPkg": "NuGet 套件",
      "overview.kpiNs": "命名空間數",
      "overview.kpiTypes": "公開型別數",
      "overview.kpiMembers": "公開成員總數",
      "overview.kpiDll": "Release DLL 大小",
      "overview.pkgHeading": "Release 組件體積",
      "overview.pkgNote": "純託管 Release DLL 實際檔案大小（無須額外原生 SNI.dll）；隨附之 Morion.SqlClient.SourceGen 僅於編譯期執行。",
      "overview.coreHeading": "核心與 Micro-ORM 入口型別",
      "overview.nsHeading": "命名空間目錄",
      "ns.types": "個型別",
      "ns.typeCol": "型別名稱",
      "ns.kindCol": "類型",
      "ns.summaryCol": "說明摘要",
      "type.inherits": "繼承自：",
      "type.implements": "實作介面：",
      "type.copyUsing": "複製 using",
      "type.copyDecl": "複製宣告",
      "type.memberFilter": "篩選成員...",
      "sec.ctors": "建構函式",
      "sec.props": "屬性",
      "sec.methods": "方法",
      "sec.events": "事件",
      "sec.fields": "欄位與常數",
      "sec.enumValues": "列舉成員",
      "sec.all": "全部",
      "common.copy": "複製",
      "common.copied": "已複製！",
      "common.noSummary": "（此項目沿用標準 ADO.NET／語意化簽章，尚無額外 XML 摘要。）",
      "common.noMembers": "目前篩選條件下沒有符合的成員。",
      "pkg.all": "全部"
    }
  };

  const pkgMap = new Map();
  const typeMap = new Map();
  const xmlCrefTypeMap = new Map();
  const nsMap = new Map();
  const pkgTypeGroups = new Map();
  let totalMembers = 0;
  let totalDllBytes = 0;

  for (const pkgObj of DATA.packages) {
    pkgMap.set(pkgObj.id, pkgObj);
    if (typeof pkgObj.dllBytes === "number" && Number.isFinite(pkgObj.dllBytes)) {
      totalDllBytes += pkgObj.dllBytes;
    }
  }

  for (const ty of DATA.types) {
    typeMap.set(ty.id, ty);
    xmlCrefTypeMap.set(ty.id, ty.id);
    const ltIdx = ty.id.indexOf("<");
    if (ltIdx > 0 && ty.id.endsWith(">")) {
      const arity = ty.id.slice(ltIdx + 1, -1).split(",").length;
      xmlCrefTypeMap.set(`${ty.id.slice(0, ltIdx)}\`${arity}`, ty.id);
    }
    if (!nsMap.has(ty.ns)) nsMap.set(ty.ns, []);
    nsMap.get(ty.ns).push(ty);

    if (!pkgTypeGroups.has(ty.pkg)) pkgTypeGroups.set(ty.pkg, new Map());
    const nsBucket = pkgTypeGroups.get(ty.pkg);
    if (!nsBucket.has(ty.ns)) nsBucket.set(ty.ns, []);
    nsBucket.get(ty.ns).push(ty);

    totalMembers += ty.ctors.length + ty.props.length + ty.methods.length + ty.events.length + ty.fields.length + ty.enumValues.length;
  }

  const searchIndex = [];
  for (const ty of DATA.types) {
    searchIndex.push({
      kindLabel: ty.kind,
      name: ty.name,
      sub: `${ty.ns} · ${ty.pkg}`,
      hash: `#${encodeURIComponent(ty.id)}`,
      hay: `${ty.name} ${ty.id} ${ty.ns} ${ty.pkg}`.toLowerCase()
    });
    const addMembers = (arr, label) => {
      for (const m of arr) {
        searchIndex.push({
          kindLabel: label,
          name: `${ty.name}.${m.name}`,
          sub: m.sig || ty.ns,
          hash: `#${encodeURIComponent(ty.id)}::${encodeURIComponent(m.name)}`,
          hay: `${ty.name}.${m.name} ${m.name}`.toLowerCase()
        });
      }
    };
    addMembers(ty.props, "Prop");
    addMembers(ty.methods, "Method");
    addMembers(ty.events, "Event");
    addMembers(ty.fields, "Field");
    addMembers(ty.enumValues, "Enum");
  }

  let lang = resolveInitialLang();
  let activePkgFilter = "all";
  let sidebarFilterText = "";
  let memberTab = "all";
  let memberSearchText = "";
  const openNamespaces = new Set([
    "Morion.SqlClient::Morion.SqlClient",
    "Morion.SqlClient::Microsoft.Data.SqlClient"
  ]);

  function resolveInitialLang() {
    const q = new URLSearchParams(window.location.search).get("lang");
    if (q === "zh-TW" || q === "en") return q;
    const saved = safeGetStorage("morion.lang");
    if (saved === "zh-TW" || saved === "en") return saved;
    return "en";
  }

  function safeGetStorage(key) {
    try { return window.localStorage.getItem(key); } catch { return null; }
  }
  function safeSetStorage(key, val) {
    try { window.localStorage.setItem(key, val); } catch { /* ignore */ }
  }
  function t(key) {
    return (I18N[lang] && I18N[lang][key]) || I18N.en[key] || key;
  }
  function formatBytes(bytes) {
    if (typeof bytes !== "number" || !Number.isFinite(bytes) || bytes <= 0) return "—";
    if (bytes >= 1024 * 1024) return `${(bytes / (1024 * 1024)).toFixed(2)} MB`;
    if (bytes >= 1024) return `${(bytes / 1024).toFixed(1)} KB`;
    return `${bytes} B`;
  }
  function formatExactBytes(bytes) {
    if (typeof bytes !== "number" || !Number.isFinite(bytes) || bytes <= 0) return "";
    return `${bytes.toLocaleString("en-US")} bytes`;
  }
  function escapeHtml(str) {
    return String(str)
      .replace(/&/g, "&amp;")
      .replace(/</g, "&lt;")
      .replace(/>/g, "&gt;")
      .replace(/"/g, "&quot;");
  }
  function getKindChar(kind) {
    if (kind === "interface") return { ch: "I", cls: "kind-i" };
    if (kind === "enum") return { ch: "E", cls: "kind-e" };
    if (kind === "delegate") return { ch: "D", cls: "kind-d" };
    if (kind.includes("struct")) return { ch: "S", cls: "kind-s" };
    return { ch: "C", cls: "kind-c" };
  }

  function formatXmlSummary(raw) {
    if (!raw) return `<span class="footer-muted">${escapeHtml(t("common.noSummary"))}</span>`;
    let out = escapeHtml(raw);
    out = out.replace(/\[\[([^|\]]+)\|([^\]]+)\]\]/g, (_, cref, label) => {
      const cleanCref = cref.includes(":") ? cref.slice(cref.indexOf(":") + 1) : cref;
      const paren = cleanCref.indexOf("(");
      const baseRef = paren >= 0 ? cleanCref.slice(0, paren) : cleanCref;
      const directId = xmlCrefTypeMap.get(baseRef);
      if (directId) {
        return `<a class="cref-link" href="#${encodeURIComponent(directId)}">${escapeHtml(label)}</a>`;
      }
      const lastDot = baseRef.lastIndexOf(".");
      if (lastDot > 0) {
        const ownerType = xmlCrefTypeMap.get(baseRef.slice(0, lastDot));
        const memName = baseRef.slice(lastDot + 1);
        if (ownerType) {
          return `<a class="cref-link" href="#${encodeURIComponent(ownerType)}::${encodeURIComponent(memName)}">${escapeHtml(label)}</a>`;
        }
      }
      return `<code>${escapeHtml(label)}</code>`;
    });
    out = out.replace(/`([^`]+)`/g, (_, code) => `<code>${code}</code>`);
    return out;
  }

  const shortNameToId = new Map();
  for (const ty of DATA.types) {
    const simple = ty.name.split("<")[0];
    if (!shortNameToId.has(simple)) shortNameToId.set(simple, ty.id);
    else shortNameToId.set(simple, null);
  }

  function formatSignatureHtml(sig) {
    const escaped = escapeHtml(sig);
    const kwSet = new Set(["public", "static", "sealed", "abstract", "readonly", "ref", "record", "class", "struct", "interface", "enum", "delegate", "event", "const", "virtual", "override", "in", "out", "params", "this", "get", "set", "init", "void", "bool", "byte", "sbyte", "short", "ushort", "int", "uint", "long", "ulong", "float", "double", "decimal", "char", "string", "object", "nint", "nuint", "true", "false", "null", "default"]);
    const tokenRe = /("(?:[^"\\]|\\.)*"|\b[A-Za-z_][A-Za-z0-9_.]*\b|\b\d+(?:\.\d+)?f?\b)/g;
    return escaped.replace(tokenRe, (tok) => {
      if (tok.startsWith('"')) return `<span class="tok-str">${tok}</span>`;
      if (/^\d/.test(tok)) return `<span class="tok-num">${tok}</span>`;
      if (kwSet.has(tok)) return `<span class="tok-kw">${tok}</span>`;
      const id = shortNameToId.get(tok) || (typeMap.has(tok) ? tok : null);
      if (id) return `<a class="sig-link" href="#${encodeURIComponent(id)}">${tok}</a>`;
      return tok;
    });
  }

  function parseRoute() {
    const raw = (window.location.hash || "").replace(/^#/, "");
    if (!raw) return { view: "overview" };
    if (raw.startsWith("ns:")) return { view: "ns", ns: decodeURIComponent(raw.slice(3)) };
    const sep = raw.indexOf("::");
    if (sep >= 0) {
      return { view: "type", typeId: decodeURIComponent(raw.slice(0, sep)), member: decodeURIComponent(raw.slice(sep + 2)) };
    }
    return { view: "type", typeId: decodeURIComponent(raw), member: null };
  }

  function applyTheme(theme) {
    document.documentElement.setAttribute("data-theme", theme);
    const ico = document.getElementById("themeIcon");
    if (ico) ico.textContent = theme === "dark" ? "☀" : "☾";
    safeSetStorage("morion.theme", theme);
  }
  function setHref(id, href) {
    const el = document.getElementById(id);
    if (el) el.href = href;
  }

  function applyTranslations() {
    document.documentElement.lang = lang === "zh-TW" ? "zh-Hant" : "en";
    document.title = t("pageTitle");
    document.querySelectorAll("[data-i18n]").forEach((el) => {
      const k = el.getAttribute("data-i18n");
      if (k) el.textContent = t(k);
    });
    document.querySelectorAll("[data-i18n-placeholder]").forEach((el) => {
      const k = el.getAttribute("data-i18n-placeholder");
      if (k) el.setAttribute("placeholder", t(k));
    });
    const langLabel = document.getElementById("langLabel");
    if (langLabel) langLabel.textContent = lang === "zh-TW" ? "English" : "繁體中文";

    const qSuffix = `?lang=${lang}`;
    setHref("overviewBrandLink", `index.html${qSuffix}`);
    setHref("navOverview", `index.html${qSuffix}`);
    setHref("navTutorials", `tutorials.html${qSuffix}`);
    setHref("navBenchmarks", `benchmarks.html${qSuffix}`);
    setHref("navApi", `api.html${qSuffix}`);
    setHref("footerOverview", `index.html${qSuffix}`);
    setHref("footerTutorials", `tutorials.html${qSuffix}`);
    setHref("footerBenchmarks", `benchmarks.html${qSuffix}`);
  }

  function renderSidebarPills() {
    const host = document.getElementById("sidebarPkgPills");
    const pills = [
      { id: "all", label: t("pkg.all"), title: `${DATA.namespaces.length} namespaces · ${DATA.types.length} types` },
      ...DATA.namespaces.map((ns) => ({
        id: `ns:${ns}`,
        label: ns.replace(/^Microsoft\.Data\./, "").replace(/^Microsoft\.SqlServer\./, ""),
        title: `${ns} · ${(nsMap.get(ns) || []).length} ${t("ns.types")}`
      }))
    ];
    host.innerHTML = pills.map((p) => {
      const act = activePkgFilter === p.id ? "active" : "";
      return `<button type="button" class="pkg-pill ${act}" data-pkg="${escapeHtml(p.id)}" title="${escapeHtml(p.title)}">${escapeHtml(p.label)}</button>`;
    }).join("");
    host.querySelectorAll(".pkg-pill").forEach((btn) => {
      btn.addEventListener("click", () => {
        activePkgFilter = btn.getAttribute("data-pkg") || "all";
        renderSidebarPills();
        renderSidebarTree();
      });
    });
  }

  function renderSidebarTree() {
    const tree = document.getElementById("apiTree");
    const route = parseRoute();
    const filter = sidebarFilterText.trim().toLowerCase();

    if (route.view === "type" && typeMap.has(route.typeId)) {
      const ty = typeMap.get(route.typeId);
      openNamespaces.add(`${ty.pkg}::${ty.ns}`);
    } else if (route.view === "ns" && route.ns) {
      for (const pkgObj of DATA.packages) {
        const nsBucket = pkgTypeGroups.get(pkgObj.id);
        if (nsBucket && nsBucket.has(route.ns)) openNamespaces.add(`${pkgObj.id}::${route.ns}`);
      }
    }

    let html = "";
    for (const pkgObj of DATA.packages) {
      const nsBucket = pkgTypeGroups.get(pkgObj.id);
      if (!nsBucket) continue;

      let pkgHtml = "";
      for (const [ns, types] of nsBucket.entries()) {
        if (activePkgFilter !== "all" && activePkgFilter !== `ns:${ns}` && activePkgFilter !== pkgObj.id) continue;
        const matchingTypes = filter
          ? types.filter((ty) => ty.name.toLowerCase().includes(filter) || ns.toLowerCase().includes(filter))
          : types;
        if (matchingTypes.length === 0) continue;

        const nsKey = `${pkgObj.id}::${ns}`;
        const isOpen = filter.length > 0 || activePkgFilter !== "all" || openNamespaces.has(nsKey);
        const isNsAct = route.view === "ns" && route.ns === ns;
        pkgHtml += `
          <div class="ns-group ${isOpen ? "open" : ""}" data-ns-key="${escapeHtml(nsKey)}">
            <button type="button" class="ns-toggle ${isNsAct ? "active" : ""}" data-ns-key-btn="${escapeHtml(nsKey)}">
              <span class="ns-toggle-left">
                <span class="ns-caret">▸</span>
                <span class="ns-name-txt" title="${escapeHtml(ns)}">${escapeHtml(ns)}</span>
              </span>
              <span class="ns-count">${matchingTypes.length}</span>
            </button>
            <div class="ns-types">
              ${matchingTypes.map((ty) => {
                const kb = getKindChar(ty.kind);
                const act = route.view === "type" && route.typeId === ty.id ? "active" : "";
                return `
                  <a class="type-link ${act}" href="#${encodeURIComponent(ty.id)}" title="${escapeHtml(ty.fullName)}">
                    <span class="kind-badge ${kb.cls}">${kb.ch}</span>
                    <span class="type-link-name">${escapeHtml(ty.name)}</span>
                  </a>`;
              }).join("")}
            </div>
          </div>`;
      }

      if (pkgHtml) {
        const sizeLabel = formatBytes(pkgObj.dllBytes);
        const sizeTitle = pkgObj.dllBytes ? `Release DLL: ${formatExactBytes(pkgObj.dllBytes)}` : pkgObj.id;
        html += `
          <div class="tree-pkg-header" title="${escapeHtml(sizeTitle)}">
            <span class="tree-pkg-name">${escapeHtml(pkgObj.id)}</span>
            <span class="tree-pkg-size">${escapeHtml(sizeLabel)}</span>
          </div>${pkgHtml}`;
      }
    }

    tree.innerHTML = html || `<div class="footer-muted" style="padding:12px;">${escapeHtml(t("common.noMembers"))}</div>`;

    tree.querySelectorAll(".ns-toggle").forEach((btn) => {
      btn.addEventListener("click", () => {
        const nsKey = btn.getAttribute("data-ns-key-btn");
        if (!nsKey) return;
        if (openNamespaces.has(nsKey)) openNamespaces.delete(nsKey);
        else openNamespaces.add(nsKey);
        const grp = btn.closest(".ns-group");
        if (grp) grp.classList.toggle("open", openNamespaces.has(nsKey));
      });
    });

    tree.querySelectorAll(".type-link").forEach((a) => {
      a.addEventListener("click", () => closeMobileSidebar());
    });
  }

  function renderOverview() {
    const content = document.getElementById("apiContent");

    const pkgCards = DATA.packages.map((p) => {
      const sizeStr = formatBytes(p.dllBytes);
      const exactStr = formatExactBytes(p.dllBytes);
      return `
        <button type="button" class="glass-card pkg-footprint-card" data-select-pkg="all" title="${escapeHtml(`${p.id} · ${exactStr}`)}">
          <div class="pkg-fp-top">
            <strong>${escapeHtml(p.id)}</strong>
            <span class="dll-size-pill">${escapeHtml(sizeStr)}</span>
          </div>
          <div class="pkg-fp-meta">
            <span>${p.typeCount} ${escapeHtml(t("ns.types"))}</span>
            <span class="pkg-fp-bytes">${escapeHtml(exactStr)}</span>
          </div>
        </button>`;
    }).join("");

    const coreCards = CORE_ENTRY_IDS.filter((id) => typeMap.has(id)).map((id) => {
      const ty = typeMap.get(id);
      const kb = getKindChar(ty.kind);
      return `
        <a class="glass-card quick-card" href="#${encodeURIComponent(ty.id)}">
          <div class="quick-card-top">
            <span class="kind-badge ${kb.cls}">${kb.ch}</span>
            <span>${escapeHtml(ty.name)}</span>
          </div>
          <p>${ty.summary ? escapeHtml(ty.summary.replace(/\[\[[^|\]]+\|([^\]]+)\]\]/g, "$1").replace(/`/g, "")) : escapeHtml(ty.ns)}</p>
        </a>`;
    }).join("");

    const nsCards = DATA.namespaces.map((ns) => {
      const count = (nsMap.get(ns) || []).length;
      const desc = NS_INFO[ns] ? (lang === "zh-TW" ? NS_INFO[ns].zh : NS_INFO[ns].en) : "";
      return `
        <a class="glass-card ns-card" href="#ns:${encodeURIComponent(ns)}">
          <div class="ns-card-head">
            <strong>${escapeHtml(ns)}</strong>
            <span class="api-pill">${count} ${escapeHtml(t("ns.types"))}</span>
          </div>
          <p>${escapeHtml(desc)}</p>
        </a>`;
    }).join("");

    content.innerHTML = `
      <div class="glass-card api-header-card">
        <div class="api-title-row">
          <div class="api-title-left">
            <h1 class="api-h1">${escapeHtml(t("overview.title"))}</h1>
            <span class="api-pill">v${escapeHtml(DATA.version || "1.0.3")} · Pure .NET 10</span>
          </div>
        </div>
        <p class="api-summary">${escapeHtml(t("overview.subtitle"))}</p>
      </div>

      <div class="api-kpi-grid">
        <div class="kpi-card glass-subtle">
          <strong class="kpi-val">${DATA.packages.length}</strong>
          <span class="kpi-lbl">${escapeHtml(t("overview.kpiPkg"))}</span>
        </div>
        <div class="kpi-card glass-subtle">
          <strong class="kpi-val">${DATA.namespaces.length}</strong>
          <span class="kpi-lbl">${escapeHtml(t("overview.kpiNs"))}</span>
        </div>
        <div class="kpi-card glass-subtle">
          <strong class="kpi-val">${DATA.types.length}</strong>
          <span class="kpi-lbl">${escapeHtml(t("overview.kpiTypes"))}</span>
        </div>
        <div class="kpi-card glass-subtle">
          <strong class="kpi-val">${totalMembers.toLocaleString("en-US")}</strong>
          <span class="kpi-lbl">${escapeHtml(t("overview.kpiMembers"))}</span>
        </div>
        <div class="kpi-card glass-subtle" title="${escapeHtml(`Release DLL size: ${formatExactBytes(totalDllBytes)}`)}">
          <strong class="kpi-val">${escapeHtml(formatBytes(totalDllBytes))}</strong>
          <span class="kpi-lbl">${escapeHtml(t("overview.kpiDll"))}</span>
        </div>
      </div>

      <h2 class="api-section-h2">${escapeHtml(t("overview.pkgHeading"))}</h2>
      <p class="api-section-note">${escapeHtml(t("overview.pkgNote"))}</p>
      <div class="pkg-footprint-grid">${pkgCards}</div>

      <h2 class="api-section-h2">${escapeHtml(t("overview.coreHeading"))}</h2>
      <div class="quick-grid">${coreCards}</div>

      <h2 class="api-section-h2">${escapeHtml(t("overview.nsHeading"))}</h2>
      <div class="ns-grid">${nsCards}</div>
    `;

    content.querySelectorAll("[data-select-pkg]").forEach((btn) => {
      btn.addEventListener("click", () => {
        activePkgFilter = btn.getAttribute("data-select-pkg") || "all";
        renderSidebarPills();
        renderSidebarTree();
        window.location.hash = `#ns:${encodeURIComponent("Morion.SqlClient")}`;
      });
    });
  }

  function renderNamespaceView(ns) {
    const types = nsMap.get(ns) || [];
    const desc = NS_INFO[ns] ? (lang === "zh-TW" ? NS_INFO[ns].zh : NS_INFO[ns].en) : "";
    const content = document.getElementById("apiContent");

    content.innerHTML = `
      <div class="breadcrumb">
        <a href="#">${escapeHtml(t("nav.apiRef"))}</a>
        <span>›</span>
        <span>Morion.SqlClient</span>
        <span>›</span>
        <strong>${escapeHtml(ns)}</strong>
      </div>

      <div class="glass-card api-header-card">
        <div class="api-title-row">
          <div class="api-title-left">
            <h1 class="api-h1 api-mono-h1">${escapeHtml(ns)}</h1>
            <span class="api-pill">${types.length} ${escapeHtml(t("ns.types"))}</span>
          </div>
          <button type="button" class="copy-btn" data-copy-raw="using ${escapeHtml(ns)};">${escapeHtml(t("type.copyUsing"))}</button>
        </div>
        <p class="api-summary">${escapeHtml(desc)}</p>
      </div>

      <div class="glass-card table-wrap">
        <table class="type-table">
          <thead>
            <tr>
              <th>${escapeHtml(t("ns.typeCol"))}</th>
              <th>${escapeHtml(t("ns.kindCol"))}</th>
              <th>${escapeHtml(t("ns.summaryCol"))}</th>
            </tr>
          </thead>
          <tbody>
            ${types.map((ty) => {
              const kb = getKindChar(ty.kind);
              return `
                <tr>
                  <td>
                    <a class="type-cell-link" href="#${encodeURIComponent(ty.id)}">
                      <span class="kind-badge ${kb.cls}">${kb.ch}</span>
                      <span>${escapeHtml(ty.name)}</span>
                    </a>
                  </td>
                  <td><span class="api-pill">${escapeHtml(ty.kind)}</span></td>
                  <td>${formatXmlSummary(ty.summary)}</td>
                </tr>`;
            }).join("")}
          </tbody>
        </table>
      </div>
    `;
  }

  function renderTypeView(typeId, focusMember) {
    const ty = typeMap.get(typeId);
    if (!ty) { renderOverview(); return; }

    const content = document.getElementById("apiContent");
    const kb = getKindChar(ty.kind);
    const pkgObj = pkgMap.get(ty.pkg);
    const pkgSizeSuffix = pkgObj && pkgObj.dllBytes ? ` · ${formatBytes(pkgObj.dllBytes)}` : "";

    const sections = [
      { key: "ctors", label: t("sec.ctors"), items: ty.ctors },
      { key: "props", label: t("sec.props"), items: ty.props },
      { key: "methods", label: t("sec.methods"), items: ty.methods },
      { key: "events", label: t("sec.events"), items: ty.events },
      { key: "fields", label: t("sec.fields"), items: ty.fields },
      { key: "enumValues", label: t("sec.enumValues"), items: ty.enumValues }
    ].filter((s) => s.items.length > 0);

    const availableTabs = new Set(sections.map((s) => s.key));
    if (memberTab !== "all" && !availableTabs.has(memberTab)) memberTab = "all";

    let inheritHtml = "";
    if (ty.baseType || (ty.interfaces && ty.interfaces.length > 0)) {
      const basePart = ty.baseType
        ? `<span>${escapeHtml(t("type.inherits"))} ${ty.baseTypeId ? `<a class="cref-link" href="#${encodeURIComponent(ty.baseTypeId)}">${escapeHtml(ty.baseType)}</a>` : `<code>${escapeHtml(ty.baseType)}</code>`}</span>`
        : "";
      const ifacePart = ty.interfaces.length > 0
        ? `<span>${escapeHtml(t("type.implements"))} ${ty.interfaces.map((i) => i.id ? `<a class="cref-link" href="#${encodeURIComponent(i.id)}">${escapeHtml(i.name)}</a>` : `<code>${escapeHtml(i.name)}</code>`).join(", ")}</span>`
        : "";
      inheritHtml = `<div class="inherit-row">${basePart}${ifacePart}</div>`;
    }

    const memberPillsHtml = sections.length > 1
      ? `<div class="member-pills">
           <button type="button" class="filter-pill ${memberTab === "all" ? "active" : ""}" data-mtab="all">${escapeHtml(t("sec.all"))}</button>
           ${sections.map((s) => `<button type="button" class="filter-pill ${memberTab === s.key ? "active" : ""}" data-mtab="${s.key}">${escapeHtml(s.label)} (${s.items.length})</button>`).join("")}
         </div>`
      : `<div></div>`;

    const q = memberSearchText.trim().toLowerCase();
    let sectionsHtml = "";
    for (const sec of sections) {
      if (memberTab !== "all" && memberTab !== sec.key) continue;
      const items = q
        ? sec.items.filter((m) => (m.name || "").toLowerCase().includes(q) || (m.sig || "").toLowerCase().includes(q) || (m.summary || "").toLowerCase().includes(q))
        : sec.items;
      if (items.length === 0) continue;

      sectionsHtml += `<h2 class="api-section-h2">${escapeHtml(sec.label)}</h2>`;
      for (const m of items) {
        if (sec.key === "enumValues") {
          const isFocus = focusMember && focusMember.toLowerCase() === m.name.toLowerCase();
          sectionsHtml += `
            <div class="glass-card member-card ${isFocus ? "member-focus" : ""}" data-member="${escapeHtml(m.name)}">
              <div class="member-head">
                <span class="member-name">${escapeHtml(m.name)} = <span class="tok-num">${escapeHtml(m.value)}</span></span>
                <button type="button" class="copy-btn" data-copy-raw="${escapeHtml(`${ty.name}.${m.name}`)}">${escapeHtml(t("common.copy"))}</button>
              </div>
              <p class="member-summary">${formatXmlSummary(m.summary)}</p>
            </div>`;
          continue;
        }

        const mName = m.name || ty.name;
        const cleanFocus = focusMember ? focusMember.split("<")[0].toLowerCase() : null;
        const isFocus = cleanFocus && mName.split("<")[0].toLowerCase() === cleanFocus;
        const paramsHtml = m.params && m.params.length > 0
          ? `<div class="member-params">${m.params.map((p) => {
              const typeHtml = p.typeId ? `<a class="cref-link" href="#${encodeURIComponent(p.typeId)}">${escapeHtml(p.type)}</a>` : escapeHtml(p.type);
              const defStr = p.defaultVal ? ` = ${escapeHtml(p.defaultVal)}` : "";
              return `<span class="param-chip">${p.modifier ? `<span class="tok-kw">${escapeHtml(p.modifier)}</span> ` : ""}${typeHtml} <strong>${escapeHtml(p.name)}</strong>${defStr}</span>`;
            }).join("")}</div>`
          : "";

        sectionsHtml += `
          <div class="glass-card member-card ${isFocus ? "member-focus" : ""}" data-member="${escapeHtml(mName)}">
            <div class="member-head">
              <span class="member-name">${escapeHtml(mName)}</span>
              <div class="member-tags">
                ${m.isStatic ? `<span class="static-tag">static</span>` : ""}
                <button type="button" class="copy-btn" data-copy-raw="${escapeHtml(m.sig)}">${escapeHtml(t("common.copy"))}</button>
              </div>
            </div>
            <div class="member-sig">${formatSignatureHtml(m.sig)}</div>
            ${paramsHtml}
            <p class="member-summary">${formatXmlSummary(m.summary)}</p>
          </div>`;
      }
    }

    if (!sectionsHtml) {
      sectionsHtml = `<div class="glass-subtle" style="padding:20px; text-align:center; color:var(--text-muted);">${escapeHtml(t("common.noMembers"))}</div>`;
    }

    content.innerHTML = `
      <div class="breadcrumb">
        <a href="#">${escapeHtml(t("nav.apiRef"))}</a>
        <span>›</span>
        <span>${escapeHtml(ty.pkg)}</span>
        <span>›</span>
        <a href="#ns:${encodeURIComponent(ty.ns)}">${escapeHtml(ty.ns)}</a>
        <span>›</span>
        <strong>${escapeHtml(ty.name)}</strong>
      </div>

      <div class="glass-card api-header-card">
        <div class="api-title-row">
          <div class="api-title-left">
            <span class="kind-badge ${kb.cls}">${kb.ch}</span>
            <h1 class="api-h1 api-mono-h1">${escapeHtml(ty.name)}</h1>
            <span class="api-pill">${escapeHtml(ty.kind)}</span>
            <span class="meta-chip">${escapeHtml(ty.pkg)}${escapeHtml(pkgSizeSuffix)}</span>
          </div>
          <button type="button" class="copy-btn" data-copy-raw="using ${escapeHtml(ty.ns)};">${escapeHtml(t("type.copyUsing"))}</button>
        </div>

        <p class="api-summary">${formatXmlSummary(ty.summary)}</p>
        ${inheritHtml}

        <div class="decl-box">
          <code>${formatSignatureHtml(ty.decl)}</code>
          <button type="button" class="copy-btn" data-copy-raw="${escapeHtml(ty.decl)}">${escapeHtml(t("type.copyDecl"))}</button>
        </div>
      </div>

      <div class="member-filter-bar glass-subtle">
        ${memberPillsHtml}
        <input id="memberSearchInput" type="search" class="matrix-search" value="${escapeHtml(memberSearchText)}" placeholder="${escapeHtml(t("type.memberFilter"))}" />
      </div>

      <div id="memberSectionsHost">${sectionsHtml}</div>
    `;

    content.querySelectorAll("[data-mtab]").forEach((btn) => {
      btn.addEventListener("click", () => {
        memberTab = btn.getAttribute("data-mtab") || "all";
        renderTypeView(typeId, null);
      });
    });

    const mInput = document.getElementById("memberSearchInput");
    if (mInput) {
      mInput.addEventListener("input", (e) => {
        memberSearchText = e.target.value;
        const caret = e.target.selectionStart;
        renderTypeView(typeId, null);
        const again = document.getElementById("memberSearchInput");
        if (again) { again.focus(); again.setSelectionRange(caret, caret); }
      });
    }

    if (focusMember) {
      const targetEl = content.querySelector(".member-focus");
      if (targetEl) targetEl.scrollIntoView({ behavior: "smooth", block: "center" });
    }
  }

  function renderMain() {
    const route = parseRoute();
    if (route.view === "ns") renderNamespaceView(route.ns);
    else if (route.view === "type") renderTypeView(route.typeId, route.member);
    else renderOverview();
    renderSidebarTree();
  }

  const searchInput = document.getElementById("apiGlobalSearch");
  const searchPop = document.getElementById("searchResultsPop");
  function updateSearchPop(q) {
    const clean = q.trim().toLowerCase();
    if (!clean) {
      searchPop.classList.add("hidden");
      searchPop.innerHTML = "";
      return;
    }
    const hits = [];
    for (let i = 0; i < searchIndex.length; i++) {
      if (searchIndex[i].hay.includes(clean)) hits.push(searchIndex[i]);
    }
    hits.sort((a, b) => {
      const aExact = a.name.toLowerCase().startsWith(clean) ? 0 : 1;
      const bExact = b.name.toLowerCase().startsWith(clean) ? 0 : 1;
      if (aExact !== bExact) return aExact - bExact;
      return (!a.hash.includes("::") ? 0 : 1) - (!b.hash.includes("::") ? 0 : 1);
    });
    if (hits.length === 0) {
      searchPop.innerHTML = `<div class="footer-muted" style="padding:10px;">${escapeHtml(t("common.noMembers"))}</div>`;
      searchPop.classList.remove("hidden");
      return;
    }
    searchPop.innerHTML = hits.slice(0, 18).map((h) => `
      <button type="button" class="search-hit" data-hash="${h.hash}">
        <span class="search-hit-main">
          <span class="search-hit-title">${escapeHtml(h.name)}</span>
          <span class="search-hit-sub">${escapeHtml(h.sub)}</span>
        </span>
        <span class="search-hit-kind">${escapeHtml(h.kindLabel)}</span>
      </button>`).join("");
    searchPop.classList.remove("hidden");
    searchPop.querySelectorAll(".search-hit").forEach((btn) => {
      btn.addEventListener("click", () => {
        const h = btn.getAttribute("data-hash");
        searchPop.classList.add("hidden");
        if (h) window.location.hash = h;
      });
    });
  }

  function closeMobileSidebar() {
    document.getElementById("apiSidebar").classList.remove("open");
    document.getElementById("sidebarBackdrop").classList.add("hidden");
  }
  function copyRaw(text, btn) {
    const done = () => {
      if (!btn) return;
      const orig = btn.textContent;
      btn.textContent = t("common.copied");
      window.setTimeout(() => { btn.textContent = orig; }, 1200);
    };
    if (navigator.clipboard && navigator.clipboard.writeText) {
      navigator.clipboard.writeText(text).then(done).catch(() => fallbackCopy(text, done));
    } else {
      fallbackCopy(text, done);
    }
  }
  function fallbackCopy(text, done) {
    const ta = document.createElement("textarea");
    ta.value = text;
    ta.style.position = "fixed";
    ta.style.opacity = "0";
    document.body.appendChild(ta);
    ta.select();
    try { document.execCommand("copy"); } catch { /* ignore */ }
    document.body.removeChild(ta);
    done();
  }

  applyTheme(safeGetStorage("morion.theme") || "dark");
  applyTranslations();
  renderSidebarPills();
  renderMain();

  window.addEventListener("hashchange", () => {
    memberTab = "all";
    memberSearchText = "";
    renderMain();
    window.scrollTo({ top: 0, behavior: "instant" });
  });

  document.getElementById("langToggle").addEventListener("click", () => {
    lang = lang === "zh-TW" ? "en" : "zh-TW";
    safeSetStorage("morion.lang", lang);
    try {
      const url = new URL(window.location.href);
      url.searchParams.set("lang", lang);
      window.history.replaceState({}, "", url.toString());
    } catch { /* ignore */ }
    applyTranslations();
    renderSidebarPills();
    renderMain();
  });

  document.getElementById("themeToggle").addEventListener("click", () => {
    const cur = document.documentElement.getAttribute("data-theme") || "dark";
    applyTheme(cur === "dark" ? "light" : "dark");
  });

  document.getElementById("sidebarFilter").addEventListener("input", (e) => {
    sidebarFilterText = e.target.value;
    renderSidebarTree();
  });

  document.getElementById("sidebarToggle").addEventListener("click", () => {
    const sb = document.getElementById("apiSidebar");
    const bd = document.getElementById("sidebarBackdrop");
    const open = sb.classList.toggle("open");
    bd.classList.toggle("hidden", !open);
  });
  document.getElementById("sidebarBackdrop").addEventListener("click", closeMobileSidebar);

  searchInput.addEventListener("input", (e) => updateSearchPop(e.target.value));
  searchInput.addEventListener("focus", (e) => { if (e.target.value.trim()) updateSearchPop(e.target.value); });

  document.addEventListener("click", (e) => {
    if (!e.target.closest(".api-search-box")) searchPop.classList.add("hidden");
  });

  document.addEventListener("keydown", (e) => {
    if (e.key === "/" && document.activeElement !== searchInput && document.activeElement?.tagName !== "INPUT") {
      e.preventDefault();
      searchInput.focus();
    } else if (e.key === "Escape") {
      searchPop.classList.add("hidden");
      closeMobileSidebar();
    }
  });

  document.body.addEventListener("click", (e) => {
    const btn = e.target.closest("[data-copy-raw]");
    if (!btn) return;
    copyRaw(btn.getAttribute("data-copy-raw") || "", btn);
  });
})();
