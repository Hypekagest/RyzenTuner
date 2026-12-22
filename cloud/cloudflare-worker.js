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
 * Optional Security Secret (recommended):
 *   Set Cloudflare Worker Secret `ADMIN_READ_TOKEN` (Settings -> Variables & Secrets -> Secret).
 *   When set, `GET /watchdog/feed` and `GET /diag` require either:
 *     - Header: `Authorization: Bearer <YOUR_SECRET>`
 *     - Query : `?token=<YOUR_SECRET>`
 *   Anonymous client POST routes (`/submit`, `/watchdog/ingest`, `/priors`) stay open with rate limiting.
 */

// Per-isolate sliding-window rate limiter (anti-spam guard on POST endpoints)
const _ipBuckets = new Map();
function isRateLimited(request, limitPerMin = 60) {
  const ip = request.headers.get("CF-Connecting-IP") || "anon";
  const now = Date.now();
  let bucket = _ipBuckets.get(ip);
  if (!bucket || now - bucket.winStart > 60_000) {
    bucket = { winStart: now, count: 0 };
  }
  bucket.count++;
  _ipBuckets.set(ip, bucket);
  if (_ipBuckets.size > 2000) {
    for (const [k, v] of _ipBuckets) {
      if (now - v.winStart > 60_000) _ipBuckets.delete(k);
    }
  }
  return bucket.count > limitPerMin;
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
  if (!expected) return null; // Backwards-compatible until user sets Cloudflare Secret ADMIN_READ_TOKEN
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

    if (request.method === "POST" && isRateLimited(request, 60)) {
      return new Response(JSON.stringify({ error: "Rate limit exceeded, retry later" }), { status: 429, headers: cors });
    }

    // -------------------------------------------------------------------------
    // 1. CLOUD FLEET ML PRIORS (POST /submit, GET /priors)
    // -------------------------------------------------------------------------
    if (request.method === "POST" && url.pathname === "/submit") {
      const rawSubmit = await request.text();
      if (!rawSubmit || rawSubmit.length > 32768) {
        return new Response(JSON.stringify({ error: "Payload too large or empty" }), { status: 400, headers: cors });
      }
      let data;
      try { data = JSON.parse(rawSubmit); }
      catch { return new Response(JSON.stringify({ error: "Invalid JSON" }), { status: 400, headers: cors }); }
      if (!data?.CpuModel || typeof data.PhysicalCores !== "number") {
        return new Response(JSON.stringify({ error: "Invalid anonymous payload" }), { status: 400, headers: cors });
      }

      const clamp = (val, min, max) => Math.min(max, Math.max(min, val));
      const key = `prior:${data.CpuModel.toUpperCase()}`;
      const existing = await env.RYZEN_FLEET.get(key, "json") || {
        CpuKey: data.CpuModel.toUpperCase(),
        SampleCount: 0,
        MeanStableCo: -20,
        StdDevCo: 6.0,
        MeanAllCoreMHz: data.StableAllCoreMHz >= 1000 && data.StableAllCoreMHz <= 7500 ? Math.round(data.StableAllCoreMHz) : 4450,
        MeanGamingPeakMHz: 4650,
        MeanVoltageV: data.StableVoltageV >= 0.70 && data.StableVoltageV <= 1.55 ? Number(data.StableVoltageV.toFixed(3)) : 1.18,
        MeanBenchSc: 0,
        MeanBenchMc: 0
      };

      const coVals = Object.values(data.StablePerCoreCo || {})
        .filter(v => typeof v === "number" && Number.isFinite(v))
        .map(v => clamp(v, -50, 30));
      const avgCo = coVals.length ? coVals.reduce((a, b) => a + b, 0) / coVals.length : existing.MeanStableCo;

      const peakVals = Object.values(data.MeasuredPerCorePeakMHz || {})
        .filter(v => typeof v === "number" && Number.isFinite(v) && v >= 1000 && v <= 7500)
        .map(v => clamp(v, 1000, 7500));
      const avgPeak = peakVals.length ? peakVals.reduce((a, b) => a + b, 0) / peakVals.length : existing.MeanGamingPeakMHz;

      const n = existing.SampleCount;
      existing.MeanStableCo = Number(((existing.MeanStableCo * n + avgCo) / (n + 1)).toFixed(2));
      existing.MeanGamingPeakMHz = Math.round((existing.MeanGamingPeakMHz * n + avgPeak) / (n + 1));

      if (typeof data.StableAllCoreMHz === "number" && Number.isFinite(data.StableAllCoreMHz) && data.StableAllCoreMHz >= 1000) {
        existing.MeanAllCoreMHz = Math.round((existing.MeanAllCoreMHz * n + clamp(data.StableAllCoreMHz, 1000, 7500)) / (n + 1));
      }
      if (typeof data.StableVoltageV === "number" && Number.isFinite(data.StableVoltageV) && data.StableVoltageV >= 0.70 && data.StableVoltageV <= 1.55) {
        existing.MeanVoltageV = Number(((existing.MeanVoltageV * n + clamp(data.StableVoltageV, 0.70, 1.55)) / (n + 1)).toFixed(3));
      }
      if (typeof data.BenchmarkSc === "number" && Number.isFinite(data.BenchmarkSc) && data.BenchmarkSc > 0) {
        existing.MeanBenchSc = Math.round((existing.MeanBenchSc * n + data.BenchmarkSc) / (n + 1));
      }
      if (typeof data.BenchmarkMc === "number" && Number.isFinite(data.BenchmarkMc) && data.BenchmarkMc > 0) {
        existing.MeanBenchMc = Math.round((existing.MeanBenchMc * n + data.BenchmarkMc) / (n + 1));
      }
      existing.SampleCount = n + 1;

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
        versions: {},
        hardware: {},
        issues: {},
        recentIncidents: []
      };

      const clientId = String(report.AnonymousClientId || report.TicketId || "ANON").slice(0, 16);
      const version = String(report.AppVersion || "unknown").slice(0, 20);
      const cpu = String(report.CpuModel || "Unknown CPU").trim().slice(0, 64);
      const codename = String(report.CpuCodename || "").trim().slice(0, 40);
      const gpu = String(report.GpuModel || "Unknown GPU").trim().slice(0, 64);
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
        const sig = String(iss.Signature || `${iss.Category || "GEN"}:${iss.Message || ""}`).slice(0, 120);
        if (!sig) continue;
        const sev = String(iss.Severity || "WARN").toUpperCase();
        const count = Math.max(1, Number(iss.Count) || 1);
        const cur = index.issues[sig] || {
          severity: sev,
          category: String(iss.Category || "GENERAL"),
          signature: sig,
          sampleMessage: String(iss.Message || "").slice(0, 320),
          stackPreview: String(iss.StackPreview || "").slice(0, 600),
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
        if (iss.Message) cur.sampleMessage = String(iss.Message).slice(0, 320);
        if (iss.StackPreview) cur.stackPreview = String(iss.StackPreview).slice(0, 600);
        if (!cur.affectedClients.includes(clientId) && cur.affectedClients.length < 100) cur.affectedClients.push(clientId);
        if (!cur.affectedHardware.includes(hwKey) && cur.affectedHardware.length < 15) cur.affectedHardware.push(hwKey);
        if (!cur.appVersions.includes(version) && cur.appVersions.length < 15) cur.appVersions.push(version);
        if (report.SmuRawDump && (cur.category.startsWith("SMU") || cur.category.startsWith("VOLT") || !cur.sampleRawDump)) {
          cur.sampleRawDump = String(report.SmuRawDump).slice(0, 360);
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
