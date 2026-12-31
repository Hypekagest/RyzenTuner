/**
 * RyzenTuner Cloud Fleet & Centralized Watchdog Aggregator — Free Cloudflare Worker (by Hypekagest)
 * Bind a Cloudflare KV namespace named `RYZEN_FLEET`.
 *
 * Endpoints:
 *   POST /submit              — Anonymous tuning telemetry for Bayesian ML priors
 *   GET  /priors              — Aggregated Bayesian ML priors for all RyzenTuner clients
 *   POST /watchdog/ingest     — Automatic anonymized crash/error/perf/hardware watchdog ingest
 *   GET  /watchdog/feed       — ONE SINGLE PERMANENT LINK summarizing ALL bugs, crashes, slow ticks & hardware health!
 *                               Default: clean Markdown ready to paste/feed into AI (?format=json for raw JSON, ?version=5.1.14, ?severity=ERROR)
 *   POST /diag & GET /diag    — Legacy per-ticket diagnostic route (kept for backwards compatibility)
 * Mandatory Security Secret (required before making repo public):
 *   Set Cloudflare Worker Secret `ADMIN_READ_TOKEN` (Settings -> Variables & Secrets -> Secret).
 *   `GET /watchdog/feed` and `GET /diag` FAIL CLOSED (HTTP 503 if unset, 401 if wrong) unless:
 *     - Header: `Authorization: Bearer <YOUR_SECRET>`
 *     - Query : `?token=<YOUR_SECRET>`
 *   Anonymous client POST routes (`/submit`, `/watchdog/ingest`, `/priors`) stay open with strict per-route rate limiting
 *   and anti-poisoning / anti-prompt-injection validation.
 */

// Per-isolate per-route sliding-window rate limiter (anti-spam & anti-poisoning guard on POST endpoints)
const _ipBuckets = new Map();
function isRateLimited(request, routeKey = "global", limitPerMin = 30) {
  const ip = request.headers.get("CF-Connecting-IP") || "anon";
  const bucketKey = `${routeKey}:${ip}`;
  const now = Date.now();
  let bucket = _ipBuckets.get(bucketKey);
  if (!bucket || now - bucket.winStart > 60_000) {
    bucket = { winStart: now, count: 0 };
  }
  bucket.count++;
  _ipBuckets.set(bucketKey, bucket);
  if (_ipBuckets.size > 4000) {
    for (const [k, v] of _ipBuckets) {
      if (now - v.winStart > 60_000) _ipBuckets.delete(k);
    }
  }
  return bucket.count > limitPerMin;
}

// Strips hidden Unicode bidi/Trojan-Source/zero-width/tag characters and neutralizes markdown code-fence breakouts
function sanitizeCleanText(val, maxLen = 200) {
  return String(val ?? "")
    .replace(/[\u0000-\u0008\u000B\u000C\u000E-\u001F\u007F\u061C\u200B-\u200F\u202A-\u202E\u2066-\u2069\uFEFF]/g, "")
    .replace(/```/g, "'''")
    .trim()
    .slice(0, maxLen);
}

function timingSafeEqualStr(a, b) {
  if (typeof a !== "string" || typeof b !== "string") return false;
  const maxLen = Math.max(a.length, b.length);
  let diff = a.length ^ b.length;
  for (let i = 0; i < maxLen; i++) {
    diff |= (a.charCodeAt(i) || 0) ^ (b.charCodeAt(i) || 0);
  }
  return diff === 0;
}

function checkAdminReadAuth(request, url, env, cors) {
  const expected = env?.ADMIN_READ_TOKEN;
  if (!expected) {
    if (String(env?.ALLOW_PUBLIC_READ || "").toLowerCase() === "true") return null;
    // Fail closed by default so a public repo can never accidentally leak private watchdog feeds
    return new Response(JSON.stringify({
      error: "Service locked: configure Cloudflare Worker Secret ADMIN_READ_TOKEN before reading diagnostic feeds."
    }), { status: 503, headers: cors });
  }
  const authHeader = request.headers.get("Authorization") || "";
  const bearer = authHeader.startsWith("Bearer ") ? authHeader.slice(7).trim() : "";
  const queryTok = (url.searchParams.get("token") || "").trim();
  const provided = bearer || queryTok;
  if (!provided || !timingSafeEqualStr(provided, String(expected))) {
    return new Response(JSON.stringify({ error: "Unauthorized: valid ADMIN_READ_TOKEN required" }), {
      status: 401,
      headers: { ...cors, "WWW-Authenticate": "Bearer" }
    });
  }
  return null;
}

export default {
  async fetch(request, env) {
    const url = new URL(request.url);
    const cors = { "Access-Control-Allow-Origin": "*", "Content-Type": "application/json; charset=utf-8" };

    if (request.method === "OPTIONS") {
      return new Response(null, {
        headers: {
          ...cors,
          "Access-Control-Allow-Methods": "GET,POST,OPTIONS",
          "Access-Control-Allow-Headers": "Content-Type,Authorization"
        }
      });
    }

    if (request.method === "POST") {
      const routeLimit = url.pathname === "/submit" ? 10 : (url.pathname === "/diag" ? 5 : 20);
      if (isRateLimited(request, url.pathname, routeLimit)) {
        return new Response(JSON.stringify({ error: "Rate limit exceeded, retry later" }), { status: 429, headers: cors });
      }
    }

    // -------------------------------------------------------------------------
    // 1. CLOUD FLEET ML PRIORS (POST /submit, GET /priors) — Anti-Poisoning Hardened
    // -------------------------------------------------------------------------
    if (request.method === "POST" && url.pathname === "/submit") {
      const rawSubmit = await request.text();
      if (!rawSubmit || rawSubmit.length > 32768) {
        return new Response(JSON.stringify({ error: "Payload too large or empty" }), { status: 400, headers: cors });
      }
      let data;
      try { data = JSON.parse(rawSubmit); }
      catch { return new Response(JSON.stringify({ error: "Invalid JSON" }), { status: 400, headers: cors }); }
      if (!data?.CpuModel || typeof data.PhysicalCores !== "number" || data.PhysicalCores < 2 || data.PhysicalCores > 128) {
        return new Response(JSON.stringify({ error: "Invalid anonymous payload" }), { status: 400, headers: cors });
      }

      const cleanCpu = sanitizeCleanText(data.CpuModel, 64).toUpperCase();
      const isShortRyzenSku = /^[1-9]\d{3}(X3D|XT|X|G|GE|GT|F|H|HS|HX|U|PRO)?$/.test(cleanCpu);
      if (!/(RYZEN|THREADRIPPER|EPYC)/.test(cleanCpu) && !isShortRyzenSku) {
        return new Response(JSON.stringify({ error: "Unsupported CPU model" }), { status: 400, headers: cors });
      }
      // Reject unstable WHEA-error runs so crashed/unstable profiles never poison fleet ML priors
      if (typeof data.WheaCount === "number" && data.WheaCount > 0) {
        return new Response(JSON.stringify({ ok: true, ignored: "whea_nonzero" }), { headers: cors });
      }

      const clamp = (val, min, max) => Math.min(max, Math.max(min, val));
      const key = `prior:${cleanCpu}`;
      const existingRaw = await env.RYZEN_FLEET.get(key, "json");
      if (!existingRaw) {
        const currentKeys = await env.RYZEN_FLEET.list({ prefix: "prior:" });
        if (currentKeys.keys.length >= 150) {
          return new Response(JSON.stringify({ error: "Model catalog cap reached" }), { status: 429, headers: cors });
        }
      }

      const existing = existingRaw || {
        CpuKey: cleanCpu,
        SampleCount: 0,
        MeanStableCo: -15,
        StdDevCo: 6.0,
        MeanAllCoreMHz: data.StableAllCoreMHz >= 2500 && data.StableAllCoreMHz <= 6200 ? Math.round(data.StableAllCoreMHz) : 4450,
        MeanGamingPeakMHz: 4650,
        MeanVoltageV: data.StableVoltageV >= 0.85 && data.StableVoltageV <= 1.35 ? Number(data.StableVoltageV.toFixed(3)) : 1.18,
        MeanBenchSc: 0,
        MeanBenchMc: 0
      };

      const coVals = Object.values(data.StablePerCoreCo || {})
        .filter(v => typeof v === "number" && Number.isFinite(v) && v >= -40 && v <= 15);
      const avgCo = coVals.length ? coVals.reduce((a, b) => a + b, 0) / coVals.length : existing.MeanStableCo;

      const peakVals = Object.values(data.MeasuredPerCorePeakMHz || {})
        .filter(v => typeof v === "number" && Number.isFinite(v) && v >= 2500 && v <= 6500);
      const avgPeak = peakVals.length ? peakVals.reduce((a, b) => a + b, 0) / peakVals.length : existing.MeanGamingPeakMHz;

      // Bounded EWMA update + per-sample corridor clamp prevents bot bursts from yanking fleet averages
      const n = existing.SampleCount;
      const alpha = n < 5 ? (1 / (n + 1)) : Math.min(0.10, 1 / (n + 1));

      const boundedCo = n > 0 ? clamp(avgCo, existing.MeanStableCo - 12, existing.MeanStableCo + 12) : clamp(avgCo, -35, 5);
      existing.MeanStableCo = Number(clamp(existing.MeanStableCo + alpha * (boundedCo - existing.MeanStableCo), -35, 5).toFixed(2));

      const boundedPeak = n > 0 ? clamp(avgPeak, existing.MeanGamingPeakMHz - 500, existing.MeanGamingPeakMHz + 500) : clamp(avgPeak, 3000, 6500);
      existing.MeanGamingPeakMHz = Math.round(clamp(existing.MeanGamingPeakMHz + alpha * (boundedPeak - existing.MeanGamingPeakMHz), 3000, 6500));

      if (typeof data.StableAllCoreMHz === "number" && Number.isFinite(data.StableAllCoreMHz) && data.StableAllCoreMHz >= 2500 && data.StableAllCoreMHz <= 6200) {
        const boundedAc = n > 0 ? clamp(data.StableAllCoreMHz, existing.MeanAllCoreMHz - 500, existing.MeanAllCoreMHz + 500) : data.StableAllCoreMHz;
        existing.MeanAllCoreMHz = Math.round(clamp(existing.MeanAllCoreMHz + alpha * (boundedAc - existing.MeanAllCoreMHz), 2500, 6200));
      }
      if (typeof data.StableVoltageV === "number" && Number.isFinite(data.StableVoltageV) && data.StableVoltageV >= 0.85 && data.StableVoltageV <= 1.35) {
        const boundedV = n > 0 ? clamp(data.StableVoltageV, existing.MeanVoltageV - 0.10, existing.MeanVoltageV + 0.10) : data.StableVoltageV;
        existing.MeanVoltageV = Number(clamp(existing.MeanVoltageV + alpha * (boundedV - existing.MeanVoltageV), 0.85, 1.35).toFixed(3));
      }
      if (typeof data.BenchmarkSc === "number" && Number.isFinite(data.BenchmarkSc) && data.BenchmarkSc > 0 && data.BenchmarkSc <= 100000) {
        existing.MeanBenchSc = Math.round(existing.MeanBenchSc + alpha * (data.BenchmarkSc - existing.MeanBenchSc));
      }
      if (typeof data.BenchmarkMc === "number" && Number.isFinite(data.BenchmarkMc) && data.BenchmarkMc > 0 && data.BenchmarkMc <= 1000000) {
        existing.MeanBenchMc = Math.round(existing.MeanBenchMc + alpha * (data.BenchmarkMc - existing.MeanBenchMc));
      }
      existing.SampleCount = Math.min(1_000_000, n + 1);

      await env.RYZEN_FLEET.put(key, JSON.stringify(existing));
      return new Response(JSON.stringify({ ok: true, model: existing.CpuKey, samples: existing.SampleCount }), { headers: cors });
    }

    if (request.method === "GET" && url.pathname === "/priors") {
      const list = await env.RYZEN_FLEET.list({ prefix: "prior:" });
      const models = (await Promise.all(list.keys.map(k => env.RYZEN_FLEET.get(k.name, "json")))).filter(Boolean);
      return new Response(JSON.stringify({ SchemaVersion: "1.0", UpdatedAtUtc: new Date().toISOString(), Models: models }, null, 2), { headers: cors });
    }

    // -------------------------------------------------------------------------
    // 2. CENTRALIZED FLEET WATCHDOG AGGREGATOR (POST /watchdog/ingest, GET /watchdog/feed)
    // -------------------------------------------------------------------------
    if (request.method === "POST" && url.pathname === "/watchdog/ingest") {
      const rawText = await request.text();
      if (!rawText || rawText.length > 160000) {
        return new Response(JSON.stringify({ error: "Payload too large or empty" }), { status: 400, headers: cors });
      }

      let report;
      try { report = JSON.parse(rawText); }
      catch { return new Response(JSON.stringify({ error: "Invalid JSON" }), { status: 400, headers: cors }); }
      const nowIso = new Date().toISOString();
      const index = await env.RYZEN_FLEET.get("watchdog:index", "json") || {
        updatedAtUtc: nowIso,
        totalReports: 0,
        uniqueClients: [],
        recentBatchIds: [],
        versions: {},
        hardware: {},
        issues: {},
        recentIncidents: []
      };
      if (!Array.isArray(index.recentBatchIds)) index.recentBatchIds = [];

      // P2-05: Idempotent BatchId deduplication prevents retried watchdog flushes from double-counting totals
      const batchId = sanitizeCleanText(report.BatchId || "", 48);
      if (batchId && index.recentBatchIds.includes(batchId)) {
        return new Response(JSON.stringify({ ok: true, deduplicated: true, batchId, totalReports: index.totalReports }), { headers: cors });
      }
      if (batchId) {
        index.recentBatchIds.push(batchId);
        if (index.recentBatchIds.length > 250) index.recentBatchIds.shift();
      }

      const clientId = sanitizeCleanText(report.AnonymousClientId || report.TicketId || "ANON", 16);
      const version = sanitizeCleanText(report.AppVersion || "unknown", 20);
      const cpu = sanitizeCleanText(report.CpuModel || "Unknown CPU", 64);
      const codename = sanitizeCleanText(report.CpuCodename || "", 40);
      const gpu = sanitizeCleanText(report.GpuModel || "Unknown GPU", 64);
      const hwKey = `${cpu} (${codename || "Ryzen"}) | ${gpu}`;
      const perf = report.Perf || {};
      const avgTick = Number.isFinite(perf.AvgTickMs) ? Number(perf.AvgTickMs) : 0;
      const maxTick = Number.isFinite(perf.MaxTickMs) ? Number(perf.MaxTickMs) : 0;
      const slowTicks = Number.isFinite(perf.SlowTickCount) ? Number(perf.SlowTickCount) : 0;
      const smuTimeouts = Number.isFinite(report.SmuTimeouts) ? Number(report.SmuTimeouts) : 0;
      const incomingIssues = Array.isArray(report.Issues) ? report.Issues : [];

      index.updatedAtUtc = nowIso;
      index.totalReports = (index.totalReports || 0) + 1;

      if (!index.uniqueClients.includes(clientId)) {
        index.uniqueClients.push(clientId);
        if (index.uniqueClients.length > 500) index.uniqueClients.shift();
      }

      index.versions[version] = (index.versions[version] || 0) + 1;

      const hw = index.hardware[hwKey] || {
        cpu, codename, gpu,
        reports: 0,
        avgTickMs: 0,
        maxTickMs: 0,
        slowTicks: 0,
        smuTimeouts: 0,
        smuLiveOk: 0,
        issueCount: 0,
        lastVersion: version,
        lastSeenUtc: nowIso
      };
      const prevN = hw.reports;
      hw.avgTickMs = avgTick > 0 ? Number(((hw.avgTickMs * prevN + avgTick) / (prevN + 1)).toFixed(1)) : hw.avgTickMs;
      hw.maxTickMs = Math.max(hw.maxTickMs, maxTick);
      hw.slowTicks += slowTicks;
      hw.smuTimeouts += smuTimeouts;
      if (report.SmuLiveReady) hw.smuLiveOk += 1;
      hw.issueCount += incomingIssues.length;
      hw.reports = prevN + 1;
      hw.lastVersion = version;
      hw.lastSeenUtc = nowIso;
      index.hardware[hwKey] = hw;

      const sevRank = s => s === "CRITICAL" ? 3 : (s === "ERROR" ? 2 : (s === "WARN" ? 1 : 0));
      for (const iss of incomingIssues.slice(0, 30)) {
        const sig = sanitizeCleanText(iss.Signature || `${iss.Category || "GEN"}:${iss.Message || ""}`, 120);
        if (!sig) continue;
        const sev = sanitizeCleanText(iss.Severity || "WARN", 12).toUpperCase();
        const count = Math.max(1, Math.min(10000, Number(iss.Count) || 1));
        const cur = index.issues[sig] || {
          severity: sev,
          category: sanitizeCleanText(iss.Category || "GENERAL", 32),
          signature: sig,
          sampleMessage: sanitizeCleanText(iss.Message || "", 320),
          stackPreview: sanitizeCleanText(iss.StackPreview || "", 600),
          totalOccurrences: 0,
          affectedClients: [],
          affectedHardware: [],
          appVersions: [],
          firstSeenUtc: nowIso,
          lastSeenUtc: nowIso,
          sampleRawDump: ""
        };
        if (sevRank(sev) > sevRank(cur.severity)) cur.severity = sev;
        cur.totalOccurrences += count;
        cur.lastSeenUtc = nowIso;
        if (iss.Message) cur.sampleMessage = sanitizeCleanText(iss.Message, 320);
        if (iss.StackPreview) cur.stackPreview = sanitizeCleanText(iss.StackPreview, 600);
        if (!cur.affectedClients.includes(clientId) && cur.affectedClients.length < 100) cur.affectedClients.push(clientId);
        if (!cur.affectedHardware.includes(hwKey) && cur.affectedHardware.length < 15) cur.affectedHardware.push(hwKey);
        if (!cur.appVersions.includes(version) && cur.appVersions.length < 15) cur.appVersions.push(version);
        if (report.SmuRawDump && (cur.category.startsWith("SMU") || cur.category.startsWith("VOLT") || !cur.sampleRawDump)) {
          cur.sampleRawDump = sanitizeCleanText(report.SmuRawDump, 360);
        }
        index.issues[sig] = cur;
      }

      // Cap stored issue fingerprints to top 80 by severity + recency
      const issueEntries = Object.entries(index.issues);
      if (issueEntries.length > 80) {
        issueEntries.sort((a, b) => (sevRank(b[1].severity) - sevRank(a[1].severity)) || (b[1].totalOccurrences - a[1].totalOccurrences));
        index.issues = Object.fromEntries(issueEntries.slice(0, 80));
      }

      // Keep rolling last 15 incidents (any report with issues OR slow ticks OR timeouts)
      if (incomingIssues.length > 0 || smuTimeouts > 0 || slowTicks > 0) {
        index.recentIncidents.unshift({
          timestampUtc: nowIso,
          version,
          clientId,
          cpu: `${cpu} (${codename})`,
          gpu,
          admin: !!report.IsAdmin,
          pawnIo: !!report.PawnIoInstalled,
          smuLive: !!report.SmuLiveReady,
          smuTimeouts,
          vcore: String(report.LastLiveVcore || ""),
          temp: String(report.LastLiveTemp || ""),
          avgTickMs: avgTick,
          maxTickMs: maxTick,
          issues: incomingIssues.slice(0, 8).map(i => `[${i.Severity}] ${i.Signature}: ${String(i.Message || "").slice(0, 180)}`),
          smuRawDump: String(report.SmuRawDump || "").slice(0, 360)
        });
        if (index.recentIncidents.length > 15) index.recentIncidents = index.recentIncidents.slice(0, 15);
      }

      await env.RYZEN_FLEET.put("watchdog:index", JSON.stringify(index));
      return new Response(JSON.stringify({ ok: true, totalReports: index.totalReports, trackedIssues: Object.keys(index.issues).length }), { headers: cors });
    }

    if (request.method === "GET" && url.pathname === "/watchdog/feed") {
      const authErr = checkAdminReadAuth(request, url, env, cors);
      if (authErr) return authErr;
      const format = (url.searchParams.get("format") || "md").toLowerCase();
      const filterVer = (url.searchParams.get("version") || "").trim();
      const filterSev = (url.searchParams.get("severity") || "").trim().toUpperCase();
      const index = await env.RYZEN_FLEET.get("watchdog:index", "json") || {
        updatedAtUtc: new Date().toISOString(),
        totalReports: 0,
        uniqueClients: [],
        versions: {},
        hardware: {},
        issues: {},
        recentIncidents: []
      };

      if (format === "json") {
        return new Response(JSON.stringify(index, null, 2), { headers: cors });
      }

      const sevRank = s => s === "CRITICAL" ? 3 : (s === "ERROR" ? 2 : (s === "WARN" ? 1 : 0));
      let issuesList = Object.values(index.issues || {});
      if (filterVer) issuesList = issuesList.filter(i => (i.appVersions || []).includes(filterVer));
      if (filterSev) issuesList = issuesList.filter(i => i.severity === filterSev);
      issuesList.sort((a, b) => (sevRank(b.severity) - sevRank(a.severity)) || (b.totalOccurrences - a.totalOccurrences));

      const md = [];
      md.push(`# RyzenTuner — Fleet Watchdog Live Feed`);
      md.push(`Updated: ${index.updatedAtUtc} | Reports: ${index.totalReports} | Unique PCs: ${(index.uniqueClients || []).length} | Versions: ${Object.entries(index.versions || {}).map(([v, c]) => `v${v} (${c})`).join(", ") || "none"}`);
      md.push("");

      md.push(`## 1. Prioritized Bugs, Crashes & Anomalies (${issuesList.length})`);
      if (issuesList.length === 0) {
        md.push("No issues reported yet. Fleet is 100% healthy!");
      } else {
        for (const i of issuesList) {
          md.push(`### [${i.severity}] ${i.signature} — ${i.totalOccurrences}x (${(i.affectedClients || []).length} PC)`);
          md.push(`- **Versions:** ${(i.appVersions || []).join(", ")} | **Last seen:** ${i.lastSeenUtc}`);
          md.push(`- **Hardware:** ${(i.affectedHardware || []).slice(0, 4).join(" ; ")}`);
          md.push(`- **Message:** ${i.sampleMessage}`);
          if (i.stackPreview) {
            md.push("```");
            md.push(i.stackPreview);
            md.push("```");
          }
          if (i.sampleRawDump) {
            md.push(`- **SMU Raw:** \`${i.sampleRawDump}\``);
          }
          md.push("");
        }
      }

      md.push(`## 2. Hardware & Performance Matrix`);
      md.push(`| CPU & GPU | Reports | SMU Live | Timeouts | Avg Tick | Max Tick | Slow Ticks | Issues | Last Ver |`);
      md.push(`|---|---:|---:|---:|---:|---:|---:|---:|---|`);
      for (const h of Object.values(index.hardware || {})) {
        md.push(`| ${h.cpu} (${h.codename}) / ${h.gpu} | ${h.reports} | ${h.smuLiveOk}/${h.reports} | ${h.smuTimeouts} | ${h.avgTickMs} ms | ${h.maxTickMs} ms | ${h.slowTicks} | ${h.issueCount} | v${h.lastVersion} |`);
      }
      md.push("");

      const incidents = (index.recentIncidents || []).filter(r => !filterVer || r.version === filterVer);
      md.push(`## 3. Latest ${incidents.length} Detailed Incidents`);
      for (const inc of incidents) {
        md.push(`- **${inc.timestampUtc}** [v${inc.version}] \`${inc.cpu}\` / \`${inc.gpu}\` | Admin=${inc.admin} PawnIO=${inc.pawnIo} SMU=${inc.smuLive} Timeouts=${inc.smuTimeouts} | Vcore=${inc.vcore} Temp=${inc.temp} | Tick avg=${inc.avgTickMs}ms max=${inc.maxTickMs}ms`);
        for (const line of (inc.issues || [])) md.push(`  - ${line}`);
        if (inc.smuRawDump) md.push(`  - Raw: \`${inc.smuRawDump}\``);
      }

      return new Response(md.join("\n"), {
        headers: {
          "Access-Control-Allow-Origin": "*",
          "Content-Type": "text/markdown; charset=utf-8"
        }
      });
    }

    // -------------------------------------------------------------------------
    // 3. LEGACY SINGLE-TICKET DIAGNOSTICS (POST /diag, GET /diag)
    // -------------------------------------------------------------------------
    if (request.method === "POST" && url.pathname === "/diag") {
      const rawText = await request.text();
      if (!rawText || rawText.length > 150000) {
        return new Response(JSON.stringify({ error: "Payload too large or empty" }), { status: 400, headers: cors });
      }
      let diag;
      try { diag = JSON.parse(rawText); }
      catch { return new Response(JSON.stringify({ error: "Invalid JSON" }), { status: 400, headers: cors }); }
      const id = (diag?.TicketId || `RT-${crypto.randomUUID().slice(0, 6).toUpperCase()}`).replace(/[^A-Z0-9-]/gi, "");
      await env.RYZEN_FLEET.put(`diag:${id}`, JSON.stringify(diag), { expirationTtl: 60 * 60 * 24 * 30 });
      return new Response(JSON.stringify({ ok: true, ticketId: id }), { headers: cors });
    }

    if (request.method === "GET" && url.pathname === "/diag") {
      const authErr = checkAdminReadAuth(request, url, env, cors);
      if (authErr) return authErr;
      const id = (url.searchParams.get("id") || "").replace(/[^A-Z0-9-]/gi, "");
      if (id) {
        const report = await env.RYZEN_FLEET.get(`diag:${id}`, "json");
        if (!report) return new Response(JSON.stringify({ error: "Not found" }), { status: 404, headers: cors });
        return new Response(JSON.stringify(report, null, 2), { headers: cors });
      }
      const list = await env.RYZEN_FLEET.list({ prefix: "diag:" });
      return new Response(JSON.stringify({ tickets: list.keys.map(k => k.name.replace("diag:", "")) }, null, 2), { headers: cors });
    }

    return new Response(JSON.stringify({
      service: "RyzenTuner Cloud Fleet & Watchdog",
      endpoints: ["POST /submit", "GET /priors", "POST /watchdog/ingest", "GET /watchdog/feed", "GET /watchdog/feed?format=json"]
    }), { headers: cors });
  }
};
