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

      const key = `prior:${data.CpuModel.toUpperCase()}`;
      const existing = await env.RYZEN_FLEET.get(key, "json") || {
        CpuKey: data.CpuModel.toUpperCase(),
        SampleCount: 0,
        MeanStableCo: -20,
        StdDevCo: 6.0,
        MeanAllCoreMHz: data.StableAllCoreMHz || 4450,
        MeanGamingPeakMHz: 4650,
        MeanVoltageV: data.StableVoltageV || 1.18,
        MeanBenchSc: 0,
        MeanBenchMc: 0
      };

      const coVals = Object.values(data.StablePerCoreCo || {});
      const avgCo = coVals.length ? coVals.reduce((a, b) => a + b, 0) / coVals.length : existing.MeanStableCo;
      const peakVals = Object.values(data.MeasuredPerCorePeakMHz || {});
      const avgPeak = peakVals.length ? peakVals.reduce((a, b) => a + b, 0) / peakVals.length : existing.MeanGamingPeakMHz;

      const n = existing.SampleCount;
      existing.MeanStableCo = Number(((existing.MeanStableCo * n + avgCo) / (n + 1)).toFixed(2));
      existing.MeanGamingPeakMHz = Math.round((existing.MeanGamingPeakMHz * n + avgPeak) / (n + 1));
      if (data.StableAllCoreMHz > 1000) existing.MeanAllCoreMHz = Math.round((existing.MeanAllCoreMHz * n + data.StableAllCoreMHz) / (n + 1));
      if (data.BenchmarkMc > 0) existing.MeanBenchMc = Math.round((existing.MeanBenchMc * n + data.BenchmarkMc) / (n + 1));
      existing.SampleCount = n + 1;

      await env.RYZEN_FLEET.put(key, JSON.stringify(existing));
      return new Response(JSON.stringify({ ok: true, model: existing.CpuKey, samples: existing.SampleCount }), { headers: cors });
    }

    if (request.method === "GET" && url.pathname === "/priors") {
      const list = await env.RYZEN_FLEET.list({ prefix: "prior:" });
      const models = (await Promise.all(list.keys.map(k => env.RYZEN_FLEET.get(k.name, "json")))).filter(Boolean);
      return new Response(JSON.stringify({ SchemaVersion: "1.0", UpdatedAtUtc: new Date().toISOString(), Models: models }, null, 2), { headers: cors });
    }

    return new Response(JSON.stringify({ service: "RyzenTuner Cloud Fleet", endpoints: ["POST /submit", "GET /priors"] }), { headers: cors });
  }
};
