(() => {
  "use strict";

  const DATA = window.MORION_SQLCLIENT_BENCHMARKS;
  if (!DATA) return;

  const I18N = {
    en: {
      pageTitle: "Benchmarks & Verification — Morion SqlClient v1.0.3",
      "nav.overview": "Overview",
      "nav.tutorials": "Tutorials",
      "nav.benchmarks": "Benchmarks",
      "nav.apiDocs": "API Docs",
      "nav.searchPlaceholder": "Search B1-B10, W1-W9, MARS...",
      "hero.eyebrow": "REPRODUCIBLE BENCHMARKS · LATIN-SQUARE INTERLEAVED · PARITY VERIFIED",
      "hero.title": "Benchmarks, Tail Latency & Verification Suites",
      "hero.subtitle": "Same-host, same-database Latin-Square measurements comparing Morion.SqlClient (NativeAOT & JIT) against official Microsoft.Data.SqlClient 7.1.2 across micro, real-world concurrency, SQL 2025 JSON/VECTOR, and 50k Mono8 media workloads.",
      "kpi.speed": "NativeAOT vs Official 7.1.2",
      "kpi.alloc": "Managed Allocation Saved",
      "kpi.tests": "1,369 Orm + 29 Oracle · 16/16 AOT",
      "kpi.ws": "44.31 MB vs 105.13 MB",
      "pillars.micro": "1. Micro-Benchmarks (B1–B10b)",
      "pillars.realworld": "2. Real-World (W1a–W9)",
      "pillars.media": "3. 50k Mono8 Media (M1–M3)",
      "pillars.verification": "4. Verification & Parity",
      "pillars.repro": "5. Reproducible CLI",
      "micro.title": "1. Cold Start & Micro-Benchmarks (B1–B10b)",
      "micro.subtitle": "6-round Latin-Square interleaved medians (Cold Start: 27 runs) comparing Morion NativeAOT, Morion JIT, and Official Microsoft.Data.SqlClient 7.1.2.",
      "micro.searchPlaceholder": "Filter workload...",
      "micro.noResults": "No matching micro-benchmarks for the current filter.",
      "rw.title": "2. Real-World Production Scenarios (W1a–W9)",
      "rw.subtitle": "3×3 Latin-Square medians with zero-forced-GC steady-state telemetry: connection pool saturation, TCP+TLS, concurrent async transactions, MARS, SQL 2025 1536-dim VECTOR, and 100k struct aggregation.",
      "rw.colScenario": "Scenario",
      "rw.colAot": "NativeAOT",
      "rw.colJit": "Morion JIT",
      "rw.colOff": "Official 7.1.2",
      "rw.colSpeedup": "Speedup",
      "rw.colP99": "P99 Tail / Memory",
      "rw.colAlloc": "Alloc Delta",
      "media.title": "3. 50,000 Mono8 Media Streaming (3,125 MiB) & Trade-Off Analysis",
      "media.subtitle": "Large binary streaming (VARBINARY(MAX) 64 KiB × 50,000 tiles) verifying zero-LOH steady-state behavior and honest speed/memory trade-offs.",
      "media.colPhase": "Workload",
      "media.colSpeedup": "AOT Speedup",
      "media.colAlloc": "Alloc (AOT vs Off)",
      "media.colDelta": "Alloc Delta",
      "ver.title": "4. Test Suites, Oracle Parity & Cross-Platform Verification",
      "ver.subtitle": "Zero-warning builds, double-blind parity against Official 7.1.2, NativeAOT live smoke, and cross-platform Linux / Android verification.",
      "repro.title": "5. Reproduce Locally",
      "repro.subtitle": "Run full Release build, unit & oracle tests, NativeAOT live smoke, and all three Latin-Square benchmark harnesses.",
      "common.copy": "Copy",
      "common.copied": "Copied!",
      "footer.copy": "Copyright (c) 2026 Morion Contributors · MITNC-1.0 License",
      "footer.benchMdEn": "BENCHMARKS_AND_TESTS.md",
      "footer.benchMdZh": "BENCHMARKS_AND_TESTS.zh-TW.md",
      "footer.readmeEn": "README (English)",
      "footer.readmeZh": "README (繁體中文)"
    },
    "zh-TW": {
      pageTitle: "效能基準與測試驗證 — Morion SqlClient v1.0.3",
      "nav.overview": "總覽首頁",
      "nav.tutorials": "教學與遷移",
      "nav.benchmarks": "效能基準",
      "nav.apiDocs": "API 文件",
      "nav.searchPlaceholder": "搜尋 B1-B10、W1-W9、MARS...",
      "hero.eyebrow": "可重現效能基準 · 拉丁方陣交叉量測 · 雙盲等價驗證",
      "hero.title": "效能基準、尾端延遲與驗證套件",
      "hero.subtitle": "同機同庫拉丁方陣交叉實測 Morion.SqlClient（NativeAOT 與 JIT）對比官方 Microsoft.Data.SqlClient 7.1.2，完整涵蓋微基準、真實高併發、SQL 2025 JSON/VECTOR 與 5 萬筆 Mono8 大資產串流。",
      "kpi.speed": "NativeAOT 對比官方 7.1.2",
      "kpi.alloc": "託管配置最高降幅",
      "kpi.tests": "1,369 Orm + 29 Oracle · 16/16 AOT",
      "kpi.ws": "44.31 MB vs 105.13 MB",
      "pillars.micro": "1. 微基準 (B1–B10b)",
      "pillars.realworld": "2. 真實高併發 (W1a–W9)",
      "pillars.media": "3. 50k Mono8 串流 (M1–M3)",
      "pillars.verification": "4. 測試與雙盲驗證",
      "pillars.repro": "5. 本地重現指令",
      "micro.title": "1. 冷啟動與微基準（B1–B10b）",
      "micro.subtitle": "6 輪拉丁方陣交叉中位數（冷啟動 27 輪），比較 Morion NativeAOT、Morion JIT 與官方 Microsoft.Data.SqlClient 7.1.2。",
      "micro.searchPlaceholder": "篩選項目...",
      "micro.noResults": "找不到符合目前條件的微基準項目。",
      "rw.title": "2. 真實生產情境高併發基準（W1a–W9）",
      "rw.subtitle": "3×3 拉丁方陣中位數與零強制 GC 穩態遙測：連線池飽和、TCP+TLS、32 併發非同步交易、MARS、SQL 2025 1536 維向量與 10 萬列結構體聚合。",
      "rw.colScenario": "情境",
      "rw.colAot": "NativeAOT",
      "rw.colJit": "Morion JIT",
      "rw.colOff": "官方 7.1.2",
      "rw.colSpeedup": "加速倍數",
      "rw.colP99": "P99 尾端／記憶體",
      "rw.colAlloc": "配置降幅",
      "media.title": "3. 50,000 筆 Mono8 影像串流（3,125 MiB）與權衡分析",
      "media.subtitle": "大型二進位串流（VARBINARY(MAX) 64 KiB × 50,000 磚塊），驗證零 LOH 穩態表現與誠實的速度／記憶體權衡。",
      "media.colPhase": "項目",
      "media.colSpeedup": "AOT 加速",
      "media.colAlloc": "配置（AOT vs 官方）",
      "media.colDelta": "配置降幅",
      "ver.title": "4. 測試套件、雙盲對照與跨平台驗證",
      "ver.subtitle": "零警告建置、同行程雙盲對照官方 7.1.2、NativeAOT 實機冒煙與 Linux／Android 跨平台驗證。",
      "repro.title": "5. 本地重現指令",
      "repro.subtitle": "一鍵重現 Release 建置、單元與雙盲測試、NativeAOT 實機冒煙與三大拉丁方陣基準套件。",
      "common.copy": "複製",
      "common.copied": "已複製！",
      "footer.copy": "Copyright (c) 2026 Morion Contributors · MITNC-1.0 授權",
      "footer.benchMdEn": "BENCHMARKS_AND_TESTS.md",
      "footer.benchMdZh": "BENCHMARKS_AND_TESTS.zh-TW.md",
      "footer.readmeEn": "README（英文版）",
      "footer.readmeZh": "README（繁體中文）"
    }
  };

  let lang = resolveInitialLang();
  let activeCat = "all";
  let searchText = "";

  function resolveInitialLang() {
    const q = new URLSearchParams(window.location.search).get("lang");
    if (q === "zh-TW" || q === "en") return q;
    try {
      const saved = window.localStorage.getItem("morion.lang");
      if (saved === "zh-TW" || saved === "en") return saved;
    } catch { /* ignore */ }
    return "en";
  }

  function safeStorage(key, val) {
    try {
      if (val === undefined) return window.localStorage.getItem(key);
      window.localStorage.setItem(key, val);
    } catch { return null; }
    return null;
  }

  function t(key) {
    return (I18N[lang] && I18N[lang][key]) || I18N.en[key] || key;
  }

  function escapeHtml(str) {
    return String(str)
      .replace(/&/g, "&amp;")
      .replace(/</g, "&lt;")
      .replace(/>/g, "&gt;")
      .replace(/"/g, "&quot;");
  }

  function applyTheme(theme) {
    document.documentElement.setAttribute("data-theme", theme);
    const ico = document.getElementById("themeIcon");
    if (ico) ico.textContent = theme === "dark" ? "☀" : "☾";
    safeStorage("morion.theme", theme);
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
    setHref("brandHomeLink", `index.html${qSuffix}`);
    setHref("navOverview", `index.html${qSuffix}`);
    setHref("navTutorials", `tutorials.html${qSuffix}`);
    setHref("navBenchmarks", `benchmarks.html${qSuffix}`);
    setHref("navApi", `api.html${qSuffix}`);
    setHref("footerOverview", `index.html${qSuffix}`);
    setHref("footerTutorials", `tutorials.html${qSuffix}`);
    setHref("footerApi", `api.html${qSuffix}`);
  }

  function renderEnvStrip() {
    document.getElementById("envStrip").innerHTML = DATA.environment
      .map((e) => `<span class="meta-chip">${escapeHtml(e)}</span>`)
      .join("");
  }

  function renderMicroPills() {
    const cats = [
      { id: "all", en: "All", zh: "全部" },
      { id: "startup", en: "Startup & Parse", zh: "冷啟動與解析" },
      { id: "pooling", en: "Pooling & Batch", zh: "連線池與批次" },
      { id: "streaming", en: "Stream & Bulk/TVP", zh: "串流與 Bulk/TVP" },
      { id: "sql2025", en: "SQL 2025 & UDT", zh: "SQL 2025 與 UDT" },
      { id: "orm", en: "Micro-ORM", zh: "Micro-ORM" }
    ];
    const host = document.getElementById("microCategoryPills");
    host.innerHTML = cats.map((c) => `
      <button type="button" class="filter-pill ${activeCat === c.id ? "active" : ""}" data-cat="${c.id}">
        ${escapeHtml(lang === "zh-TW" ? c.zh : c.en)}
      </button>`).join("");
    host.querySelectorAll(".filter-pill").forEach((b) => {
      b.addEventListener("click", () => {
        activeCat = b.getAttribute("data-cat") || "all";
        renderMicroPills();
        renderMicroCards();
      });
    });
  }

  function renderMicroCards() {
    const q = searchText.trim().toLowerCase();
    const items = DATA.micro.filter((m) => {
      if (activeCat !== "all" && m.cat !== activeCat) return false;
      if (!q) return true;
      return `${m.id} ${m.nameEn} ${m.nameZh} ${m.allocDelta}`.toLowerCase().includes(q);
    });
    document.getElementById("microCount").textContent = String(items.length);
    const host = document.getElementById("microCardsContainer");
    const empty = document.getElementById("microEmpty");
    if (items.length === 0) {
      host.innerHTML = "";
      empty.classList.remove("hidden");
      return;
    }
    empty.classList.add("hidden");

    host.innerHTML = items.map((m) => {
      const maxVal = Math.max(m.aot || 0, m.jit || 0, m.official || 0, 0.01);
      const pct = (v) => v == null ? 0 : Math.max(4, Math.round((v / maxVal) * 100));
      const aotRow = `
        <div class="bench-row is-winner">
          <div class="row-method-cell">
            <div class="row-method-top">
              <span class="engine-pill engine-morion-sw">Morion NativeAOT</span>
              <span class="method-name">${escapeHtml(m.id)} · AOT</span>
            </div>
          </div>
          <div class="bar-track"><div class="bar-fill bar-morion-sw" style="width:${pct(m.aot)}%"></div></div>
          <div class="mean-cell">${m.aot.toFixed(2)} ${m.unit}</div>
          <div class="ratio-cell">${m.speedupAot ? `<span class="ratio-badge ratio-fast">${m.speedupAot.toFixed(2)}× faster</span>` : `<span class="ratio-badge ratio-parity">Standalone</span>`}</div>
          <div class="alloc-cell">${escapeHtml(m.allocAot)}</div>
        </div>`;

      const jitRow = `
        <div class="bench-row">
          <div class="row-method-cell">
            <div class="row-method-top">
              <span class="engine-pill engine-morion-hw">Morion JIT</span>
              <span class="method-name">${escapeHtml(m.id)} · JIT</span>
            </div>
          </div>
          <div class="bar-track"><div class="bar-fill bar-morion-hw" style="width:${pct(m.jit)}%"></div></div>
          <div class="mean-cell">${m.jit.toFixed(2)} ${m.unit}</div>
          <div class="ratio-cell">${m.speedupJit ? `<span class="ratio-badge ratio-fast">${m.speedupJit.toFixed(2)}× faster</span>` : `<span class="ratio-badge ratio-parity">Standalone</span>`}</div>
          <div class="alloc-cell">${escapeHtml(m.allocDelta)}</div>
        </div>`;

      const offRow = m.official != null ? `
        <div class="bench-row">
          <div class="row-method-cell">
            <div class="row-method-top">
              <span class="engine-pill engine-skia">Official 7.1.2</span>
              <span class="method-name">Microsoft.Data.SqlClient</span>
            </div>
          </div>
          <div class="bar-track"><div class="bar-fill bar-skia" style="width:${pct(m.official)}%"></div></div>
          <div class="mean-cell">${m.official.toFixed(2)} ${m.unit}</div>
          <div class="ratio-cell"><span class="ratio-badge ratio-baseline">1.00× baseline</span></div>
          <div class="alloc-cell">${escapeHtml(m.allocOfficial)}</div>
        </div>` : "";

      return `
        <article class="glass-card scenario-card">
          <div class="scenario-header">
            <div class="scenario-title-wrap">
              <h3 class="scenario-name">${escapeHtml(lang === "zh-TW" ? m.nameZh : m.nameEn)}</h3>
            </div>
            <span class="status-badge status-pass">${escapeHtml(m.allocDelta)}</span>
          </div>
          <div class="scenario-rows">${aotRow}${jitRow}${offRow}</div>
        </article>`;
    }).join("");
  }

  function renderRealWorld() {
    const q = searchText.trim().toLowerCase();
    const rows = q
      ? DATA.realworld.filter((r) => `${r.id} ${r.nameEn} ${r.nameZh} ${r.p99}`.toLowerCase().includes(q))
      : DATA.realworld;
    document.getElementById("realworldBody").innerHTML = rows.map((r) => `
      <tr>
        <td><strong>${escapeHtml(lang === "zh-TW" ? r.nameZh : r.nameEn)}</strong></td>
        <td class="num-col"><strong>${escapeHtml(r.aot)}</strong></td>
        <td class="num-col">${escapeHtml(r.jit)}</td>
        <td class="num-col">${escapeHtml(r.off)}</td>
        <td class="num-col"><span class="ratio-badge ratio-fast">${escapeHtml(r.speedup)}</span></td>
        <td class="num-col">${escapeHtml(r.p99)}</td>
        <td class="num-col"><span class="status-badge status-pass">${escapeHtml(r.alloc)}</span></td>
      </tr>`).join("");
  }

  function renderMediaAndTradeoffs() {
    document.getElementById("mediaBody").innerHTML = DATA.media.map((m) => `
      <tr>
        <td><strong>${escapeHtml(lang === "zh-TW" ? m.nameZh : m.nameEn)}</strong></td>
        <td class="num-col"><strong>${escapeHtml(m.aot)}</strong></td>
        <td class="num-col">${escapeHtml(m.jit)}</td>
        <td class="num-col">${escapeHtml(m.off)}</td>
        <td class="num-col">${escapeHtml(m.speedup)}</td>
        <td class="num-col">${escapeHtml(m.alloc)}</td>
        <td class="num-col"><span class="status-badge status-pass">${escapeHtml(m.delta)}</span></td>
      </tr>`).join("");

    document.getElementById("tradeoffGrid").innerHTML = DATA.tradeoffs.map((tr) => `
      <article class="glass-card conf-card">
        <div class="conf-top">
          <div>
            <h3 class="conf-title">${escapeHtml(lang === "zh-TW" ? tr.titleZh : tr.titleEn)}</h3>
            <span class="conf-standard">${escapeHtml(tr.ref)}</span>
          </div>
          <span class="status-badge status-pass">${escapeHtml(tr.badge)}</span>
        </div>
        <div class="conf-meta-row">
          <span class="conf-vectors">${escapeHtml(tr.score)}</span>
        </div>
        <div class="conf-metrics">${escapeHtml(lang === "zh-TW" ? tr.bodyZh : tr.bodyEn)}</div>
      </article>`).join("");
  }

  function renderVerificationAndRepro() {
    document.getElementById("verificationGrid").innerHTML = DATA.verification.map((v) => `
      <article class="glass-card conf-card">
        <div class="conf-top">
          <div>
            <h3 class="conf-title">${escapeHtml(lang === "zh-TW" ? v.titleZh : v.titleEn)}</h3>
            <span class="conf-standard">${escapeHtml(v.standard)}</span>
          </div>
          <span class="status-badge status-pass">PASS</span>
        </div>
        <div class="conf-meta-row">
          <span class="conf-ref">${escapeHtml(v.ref)}</span>
          <span class="conf-vectors">${v.passed} / ${v.total}</span>
        </div>
        <div class="conf-progress-track"><div class="conf-progress-fill" style="width:100%"></div></div>
        <div class="conf-metrics">${escapeHtml(lang === "zh-TW" ? v.detailsZh : v.detailsEn)}</div>
      </article>`).join("");

    document.getElementById("reproCommands").innerHTML = DATA.repro.map((c, idx) => `
      <div class="cmd-box">
        <div class="cmd-label">${escapeHtml(c.label)}</div>
        <div class="cmd-row">
          <code id="reproCmd${idx}">${escapeHtml(c.cmd)}</code>
          <button class="copy-btn" type="button" data-copy-target="reproCmd${idx}">${escapeHtml(t("common.copy"))}</button>
        </div>
      </div>`).join("");
  }

  function copyText(text, btn) {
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

  function renderAll() {
    applyTranslations();
    renderEnvStrip();
    renderMicroPills();
    renderMicroCards();
    renderRealWorld();
    renderMediaAndTradeoffs();
    renderVerificationAndRepro();
  }

  applyTheme(safeStorage("morion.theme") || "dark");
  renderAll();

  document.getElementById("langToggle").addEventListener("click", () => {
    lang = lang === "zh-TW" ? "en" : "zh-TW";
    safeStorage("morion.lang", lang);
    try {
      const url = new URL(window.location.href);
      url.searchParams.set("lang", lang);
      window.history.replaceState({}, "", url.toString());
    } catch { /* ignore */ }
    renderAll();
  });

  document.getElementById("themeToggle").addEventListener("click", () => {
    const cur = document.documentElement.getAttribute("data-theme") || "dark";
    applyTheme(cur === "dark" ? "light" : "dark");
  });

  const gSearch = document.getElementById("globalSearch");
  const mSearch = document.getElementById("microSearch");
  if (gSearch) {
    gSearch.addEventListener("input", (e) => {
      searchText = e.target.value;
      if (mSearch) mSearch.value = searchText;
      renderMicroCards();
      renderRealWorld();
    });
  }
  if (mSearch) {
    mSearch.addEventListener("input", (e) => {
      searchText = e.target.value;
      if (gSearch) gSearch.value = searchText;
      renderMicroCards();
      renderRealWorld();
    });
  }

  document.body.addEventListener("click", (e) => {
    const btn = e.target.closest("[data-copy-target]");
    if (!btn) return;
    const el = document.getElementById(btn.getAttribute("data-copy-target"));
    if (el) copyText(el.textContent || "", btn);
  });
})();
