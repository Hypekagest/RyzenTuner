/**
 * RyzenTuner Cloud Fleet Collector — Free Cloudflare Worker (by Hypekagest)
 * Bind a Cloudflare KV namespace named `RYZEN_FLEET` to collect anonymous tuning telemetry
 * and serve aggregated Bayesian priors back to all RyzenTuner clients.
 */
export default {
  async fetch(request, env) {
    const url = new URL(request.url);
    const cors = { "Access-Control-Allow-Origin": "*", "Content-Type": "application/json" };

    if (request.method === "OPTIONS") {
      return new Response(null, { headers: { ...cors, "Access-Control-Allow-Methods": "GET,POST,OPTIONS", "Access-Control-Allow-Headers": "Content-Type" } });
    }

    if (request.method === "POST" && url.pathname === "/submit") {
      const data = await request.json();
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
        const clampedAllCore = clamp(data.StableAllCoreMHz, 1000, 7500);
        existing.MeanAllCoreMHz = Math.round((existing.MeanAllCoreMHz * n + clampedAllCore) / (n + 1));
      }

      if (typeof data.StableVoltageV === "number" && Number.isFinite(data.StableVoltageV) && data.StableVoltageV >= 0.70 && data.StableVoltageV <= 1.55) {
        const clampedVolt = clamp(data.StableVoltageV, 0.70, 1.55);
        existing.MeanVoltageV = Number(((existing.MeanVoltageV * n + clampedVolt) / (n + 1)).toFixed(3));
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

    // Anonymous cross-system diagnostic watchdog reports (POST /diag, GET /diag?id=RT-XXXXXX)
    if (request.method === "POST" && url.pathname === "/diag") {
      const rawText = await request.text();
      if (!rawText || rawText.length > 150000) {
        return new Response(JSON.stringify({ error: "Payload too large or empty" }), { status: 400, headers: cors });
      }
      const diag = JSON.parse(rawText);
      const id = (diag?.TicketId || `RT-${crypto.randomUUID().slice(0, 6).toUpperCase()}`).replace(/[^A-Z0-9-]/gi, "");
      await env.RYZEN_FLEET.put(`diag:${id}`, JSON.stringify(diag), { expirationTtl: 60 * 60 * 24 * 30 });
      return new Response(JSON.stringify({ ok: true, ticketId: id }), { headers: cors });
    }

    if (request.method === "GET" && url.pathname === "/diag") {
      const id = (url.searchParams.get("id") || "").replace(/[^A-Z0-9-]/gi, "");
      if (id) {
        const report = await env.RYZEN_FLEET.get(`diag:${id}`, "json");
        if (!report) return new Response(JSON.stringify({ error: "Not found" }), { status: 404, headers: cors });
        return new Response(JSON.stringify(report, null, 2), { headers: cors });
      }
      const list = await env.RYZEN_FLEET.list({ prefix: "diag:" });
      return new Response(JSON.stringify({ tickets: list.keys.map(k => k.name.replace("diag:", "")) }, null, 2), { headers: cors });
    }

    return new Response(JSON.stringify({ service: "RyzenTuner Cloud Fleet", endpoints: ["POST /submit", "GET /priors", "POST /diag", "GET /diag"] }), { headers: cors });
  }
};
