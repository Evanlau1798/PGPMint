import * as openpgp from 'openpgp';

interface Env {
  GITHUB_OWNER: string;
  GITHUB_REPO: string;
  TARGET_BRANCH: string;
  COMMITTER_NAME: string;
  COMMITTER_EMAIL: string;
  MAX_SUBMISSIONS_PER_HOUR?: string;
  GITHUB_TOKEN: string;
  BENCHMARK_PGP_PRIVATE_KEY?: string;
  BENCHMARK_PGP_PASSPHRASE?: string;
  RATE_LIMIT_KV?: KVNamespace;
}

interface CurveDataPoint {
  targetPct: number;
  actualGhps: number;
  powerMedianW: number;
  powerMinW: number;
  powerMaxW: number;
  mhpw: number;
  gpuUtilPct: number;
  grClockMhz: number | null;
  memClockMhz: number | null;
  tempC: number | null;
  pState?: string | null;
  pstate?: string | null;
  throttleFlags: string | null;
}

interface CurveSubmission {
  schemaVersion: number;
  appVersion: string;
  measuredAtUtc: string;
  environment: { osFamily: string; osVersion: string; arch: string };
  gpu: {
    model: string;
    slug: string;
    vendor: string;
    count: number;
    backend: string;
    kernelVersion: string;
    driverVersion: string;
    vramMiB: number;
    powerLimitEnforcedW: number;
    powerLimitDefaultW: number;
    powerCapBucket: string;
  };
  workload: {
    patternMask: string;
    sliding: boolean;
    settleSeconds: number;
    measureSeconds: number;
    stabilitySeconds: number;
  };
  contentionAudit: {
    preflightClean: boolean;
    midrunClean: boolean;
    uiIsolated: boolean;
  };
  curve: CurveDataPoint[];
  stability60s: {
    durationSeconds: number;
    meanGhps: number;
    medianGhps: number;
    minGhps: number;
    maxGhps: number;
    cvPercent: number;
    meanPowerW: number;
    meanMhpw: number;
    tempStartC: number | null;
    tempEndC: number | null;
    tempMaxC: number | null;
    thermalThrottleSamples: number;
    powerCapSamples: number;
  };
  contentSha256: string;
}

const CANONICAL_MASK = '1145141919810114';
const EXPECTED_STEPS = [0, 100, 95, 90, 85, 80, 75, 70, 65, 60, 55, 50, 45, 40, 35, 30, 25, 20, 15, 10, 5];
const MAX_BODY_BYTES = 32 * 1024;
const PII_PATTERNS = [
  /[A-Za-z]:\\+Users\\+/i,
  /\/Users\/[A-Za-z0-9._-]+\//,
  /\/home\/[A-Za-z0-9._-]+\//,
  /GPU-[0-9a-f]{8}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{4}-[0-9a-f]{12}/i,
  /\b0000:[0-9a-f]{2}:[0-9a-f]{2}\.\d\b/i,
  /BEGIN PGP PRIVATE KEY BLOCK/i
];

function jsonResponse(payload: unknown, status = 200): Response {
  return new Response(JSON.stringify(payload), {
    status,
    headers: {
      'content-type': 'application/json; charset=utf-8',
      'access-control-allow-origin': '*',
      'access-control-allow-methods': 'POST, OPTIONS, GET',
      'access-control-allow-headers': 'content-type'
    }
  });
}

async function computeCanonicalSha256(doc: CurveSubmission): Promise<string> {
  const lines: string[] = [];
  lines.push(
    `v${doc.schemaVersion}|${doc.appVersion}|${doc.measuredAtUtc}|` +
    `${doc.environment.osFamily}|${doc.environment.osVersion}|${doc.environment.arch}`
  );
  lines.push(
    `${doc.gpu.model}|${doc.gpu.slug}|${doc.gpu.vendor}|${doc.gpu.count}|` +
    `${doc.gpu.backend}|${doc.gpu.kernelVersion}|${doc.gpu.driverVersion}|` +
    `${doc.gpu.vramMiB}|${Number(doc.gpu.powerLimitEnforcedW).toFixed(1)}|` +
    `${Number(doc.gpu.powerLimitDefaultW).toFixed(1)}|${doc.gpu.powerCapBucket}`
  );
  lines.push(
    `${doc.workload.patternMask}|${doc.workload.sliding ? '1' : '0'}|` +
    `${doc.workload.settleSeconds}|${doc.workload.measureSeconds}|${doc.workload.stabilitySeconds}|` +
    `${doc.contentionAudit.preflightClean ? '1' : '0'}|` +
    `${doc.contentionAudit.midrunClean ? '1' : '0'}|` +
    `${doc.contentionAudit.uiIsolated ? '1' : '0'}`
  );
  for (const pt of doc.curve) {
    lines.push(
      `${pt.targetPct}|${Number(pt.actualGhps).toFixed(3)}|${Number(pt.powerMedianW).toFixed(2)}|` +
      `${Number(pt.mhpw).toFixed(2)}|${Number(pt.gpuUtilPct).toFixed(1)}|` +
      `${pt.grClockMhz ?? '-'}|${pt.memClockMhz ?? '-'}|` +
      `${pt.tempC ?? '-'}|${pt.pState ?? pt.pstate ?? '-'}`
    );
  }
  const st = doc.stability60s;
  lines.push(
    `stab|${st.durationSeconds}|${Number(st.meanGhps).toFixed(3)}|${Number(st.medianGhps).toFixed(3)}|` +
    `${Number(st.cvPercent).toFixed(2)}|${Number(st.meanPowerW).toFixed(2)}|` +
    `${st.thermalThrottleSamples}|${st.powerCapSamples}`
  );
  const encoded = new TextEncoder().encode(lines.join('\n'));
  const digest = await crypto.subtle.digest('SHA-256', encoded);
  return Array.from(new Uint8Array(digest))
    .map((b) => b.toString(16).padStart(2, '0'))
    .join('');
}

async function validatePayload(doc: CurveSubmission, rawText: string): Promise<string | null> {
  for (const re of PII_PATTERNS) {
    if (re.test(rawText)) return 'Payload contains forbidden PII or hardware identifier.';
  }
  if (doc.schemaVersion !== 1) return 'Unsupported schemaVersion.';
  if (!doc.gpu || !/^[a-z0-9-]+$/.test(doc.gpu.slug || '')) return 'Invalid gpu.slug.';
  if (!Number.isInteger(doc.gpu.count) || doc.gpu.count < 1 || doc.gpu.count > 16) return 'Invalid gpu.count.';
  if (!['Vulkan', 'OpenCL', 'Metal', 'DirectCompute'].includes(doc.gpu.backend)) return 'Invalid gpu.backend.';
  if (!/^(stock|cap-\d+w|oc-\d+w)$/.test(doc.gpu.powerCapBucket || '')) return 'Invalid powerCapBucket.';
  if (!doc.workload || doc.workload.patternMask !== CANONICAL_MASK || doc.workload.sliding !== false) {
    return 'Workload must use canonical single non-sliding target.';
  }
  if (!doc.contentionAudit || !doc.contentionAudit.preflightClean || !doc.contentionAudit.midrunClean) {
    return 'Contaminated benchmark results are rejected.';
  }
  if (!Array.isArray(doc.curve) || doc.curve.length !== EXPECTED_STEPS.length) {
    return 'Curve must contain exactly 21 standardized load steps.';
  }
  for (let i = 0; i < EXPECTED_STEPS.length; i++) {
    const pt = doc.curve[i];
    if (!pt || pt.targetPct !== EXPECTED_STEPS[i]) return `Invalid curve step at index ${i}.`;
    if (!Number.isFinite(pt.actualGhps) || pt.actualGhps < 0 || pt.actualGhps > 5000) return 'Out-of-range actualGhps.';
    if (!Number.isFinite(pt.powerMedianW) || pt.powerMedianW < 0 || pt.powerMedianW > 5000) return 'Out-of-range powerMedianW.';
  }
  for (let i = 1; i < doc.curve.length - 1; i++) {
    const hi = doc.curve[i];
    const lo = doc.curve[i + 1];
    if (lo.actualGhps > hi.actualGhps * 1.03 + 0.05) {
      return `Throughput regression detected between ${lo.targetPct}% and ${hi.targetPct}%; curve is not authoritative.`;
    }
  }
  if (!doc.stability60s || doc.stability60s.durationSeconds < 30 || doc.stability60s.meanGhps <= 0) {
    return 'Invalid stability60s summary.';
  }
  if (doc.stability60s.cvPercent < 0 || doc.stability60s.cvPercent > 35) {
    return 'stability60s.cvPercent out of range.';
  }
  const expectedDigest = await computeCanonicalSha256(doc);
  if (String(doc.contentSha256 || '').toLowerCase() !== expectedDigest) {
    return 'Content SHA-256 digest mismatch.';
  }
  return null;
}

async function checkRateLimit(request: Request, env: Env): Promise<boolean> {
  const maxPerHour = Math.max(1, Number(env.MAX_SUBMISSIONS_PER_HOUR || '5'));
  const ip = request.headers.get('cf-connecting-ip') || 'unknown';
  const hourBucket = Math.floor(Date.now() / 3_600_000);
  const key = `rl:${ip}:${hourBucket}`;

  if (env.RATE_LIMIT_KV) {
    const cur = Number((await env.RATE_LIMIT_KV.get(key)) || '0');
    if (cur >= maxPerHour) return false;
    await env.RATE_LIMIT_KV.put(key, String(cur + 1), { expirationTtl: 3600 });
    return true;
  }

  // Fallback per-PoP cache rate limiter when KV is not bound
  const cache = caches.default;
  const cacheReq = new Request(`https://rate-limit.internal/${encodeURIComponent(key)}`);
  const hit = await cache.match(cacheReq);
  const cur = hit ? Number(await hit.text()) : 0;
  if (cur >= maxPerHour) return false;
  await cache.put(
    cacheReq,
    new Response(String(cur + 1), { headers: { 'cache-control': 'max-age=3600' } })
  );
  return true;
}

async function ghApi<T>(env: Env, method: string, path: string, body?: unknown): Promise<T> {
  const res = await fetch(`https://api.github.com${path}`, {
    method,
    headers: {
      authorization: `Bearer ${env.GITHUB_TOKEN}`,
      accept: 'application/vnd.github+json',
      'user-agent': 'PGPMint-Curve-Relay/1.0',
      'x-github-api-version': '2022-11-28',
      ...(body ? { 'content-type': 'application/json' } : {})
    },
    body: body ? JSON.stringify(body) : undefined
  });
  const text = await res.text();
  if (!res.ok) {
    throw new Error(`GitHub API ${method} ${path} failed (${res.status}): ${text.slice(0, 200)}`);
  }
  return text ? (JSON.parse(text) as T) : ({} as T);
}

/**
 * Constructs the exact canonical Git commit payload signed by `git commit -S`
 * so GitHub validates the `signature` field on `POST /git/commits` as Verified.
 */
async function signGitCommitPayload(
  treeSha: string,
  parentSha: string,
  authorName: string,
  authorEmail: string,
  unixSeconds: number,
  message: string,
  armoredPrivateKey: string,
  passphrase?: string
): Promise<string> {
  const commitPayload =
    `tree ${treeSha}\n` +
    `parent ${parentSha}\n` +
    `author ${authorName} <${authorEmail}> ${unixSeconds} +0000\n` +
    `committer ${authorName} <${authorEmail}> ${unixSeconds} +0000\n\n` +
    message;

  let privateKey = await openpgp.readPrivateKey({ armoredKey: armoredPrivateKey });
  if (passphrase && !privateKey.isDecrypted()) {
    privateKey = await openpgp.decryptKey({ privateKey, passphrase });
  }

  const msg = await openpgp.createMessage({ text: commitPayload });
  const signature = await openpgp.sign({
    message: msg,
    signingKeys: privateKey,
    detached: true,
    format: 'armored'
  });
  return String(signature).trim() + '\n';
}

export default {
  async fetch(request: Request, env: Env): Promise<Response> {
    if (request.method === 'OPTIONS') {
      return jsonResponse({ ok: true }, 204);
    }

    const url = new URL(request.url);
    if (request.method === 'GET' && url.pathname === '/health') {
      return jsonResponse({ ok: true, service: 'pgpmint-curve-submit', pgpSigningEnabled: Boolean(env.BENCHMARK_PGP_PRIVATE_KEY) });
    }

    if (request.method !== 'POST' || url.pathname !== '/api/v1/submit') {
      return jsonResponse({ ok: false, error: 'Not found.' }, 404);
    }

    if (!env.GITHUB_TOKEN) {
      return jsonResponse({ ok: false, error: 'Submission relay is not configured yet.' }, 503);
    }

    const allowed = await checkRateLimit(request, env);
    if (!allowed) {
      return jsonResponse({ ok: false, error: 'Rate limit exceeded. Try again later.' }, 429);
    }

    const rawText = await request.text();
    if (new TextEncoder().encode(rawText).byteLength > MAX_BODY_BYTES) {
      return jsonResponse({ ok: false, error: 'Payload too large (max 32 KiB).' }, 413);
    }

    let doc: CurveSubmission;
    try {
      doc = JSON.parse(rawText) as CurveSubmission;
    } catch {
      return jsonResponse({ ok: false, error: 'Invalid JSON payload.' }, 400);
    }

    const validationError = await validatePayload(doc, rawText);
    if (validationError) {
      return jsonResponse({ ok: false, error: validationError }, 400);
    }

    try {
      const owner = env.GITHUB_OWNER;
      const repo = env.GITHUB_REPO;
      const baseBranch = env.TARGET_BRANCH || 'benchmark-data';
      const shortHash = doc.contentSha256.slice(0, 8);
      const countSuffix = doc.gpu.count > 1 ? `-x${doc.gpu.count}` : '';
      const dateStamp = doc.measuredAtUtc.slice(0, 16).replace(/[-:T]/g, '').replace(/^(\d{8})(\d{4})/, '$1-$2');
      const fileName = `${dateStamp}-${doc.gpu.slug}${countSuffix}-${doc.gpu.backend.toLowerCase()}-${shortHash}.json`;
      const submissionPath = `submissions/${doc.gpu.slug}${countSuffix}/${fileName}`;
      const branchName = `curve-bot/${doc.gpu.slug}${countSuffix}-${shortHash}`;

      // 1. Read base commit & tree on benchmark-data
      const baseRef = await ghApi<{ object: { sha: string } }>(
        env, 'GET', `/repos/${owner}/${repo}/git/ref/heads/${baseBranch}`
      );
      const parentSha = baseRef.object.sha;
      const parentCommit = await ghApi<{ tree: { sha: string } }>(
        env, 'GET', `/repos/${owner}/${repo}/git/commits/${parentSha}`
      );

      // 2. Create blob + tree with the single new submission JSON
      const prettyJson = JSON.stringify(doc, null, 2) + '\n';
      const blob = await ghApi<{ sha: string }>(
        env, 'POST', `/repos/${owner}/${repo}/git/blobs`,
        { content: prettyJson, encoding: 'utf-8' }
      );
      const tree = await ghApi<{ sha: string }>(
        env, 'POST', `/repos/${owner}/${repo}/git/trees`,
        {
          base_tree: parentCommit.tree.sha,
          tree: [{ path: submissionPath, mode: '100644', type: 'blob', sha: blob.sha }]
        }
      );

      // 3. Create PGP-signed commit object
      const committerName = env.COMMITTER_NAME || 'PGPMint Benchmark Bot';
      const committerEmail = env.COMMITTER_EMAIL || 'benchmarks@pgpmint.evanlau1798.com';
      const nowUnix = Math.floor(Date.now() / 1000);
      const nowIso = new Date(nowUnix * 1000).toISOString().replace(/\.\d{3}Z$/, 'Z');
      const commitMessage = `Add efficiency curve: ${doc.gpu.model}${countSuffix} (${doc.gpu.backend}, ${doc.gpu.powerCapBucket})`;

      let signature: string | undefined;
      if (env.BENCHMARK_PGP_PRIVATE_KEY) {
        signature = await signGitCommitPayload(
          tree.sha,
          parentSha,
          committerName,
          committerEmail,
          nowUnix,
          commitMessage,
          env.BENCHMARK_PGP_PRIVATE_KEY,
          env.BENCHMARK_PGP_PASSPHRASE
        );
      }

      const commit = await ghApi<{ sha: string }>(
        env, 'POST', `/repos/${owner}/${repo}/git/commits`,
        {
          message: commitMessage,
          tree: tree.sha,
          parents: [parentSha],
          author: { name: committerName, email: committerEmail, date: nowIso },
          committer: { name: committerName, email: committerEmail, date: nowIso },
          ...(signature ? { signature } : {})
        }
      );

      // 4. Create branch ref & open Pull Request against benchmark-data
      await ghApi(env, 'POST', `/repos/${owner}/${repo}/git/refs`, {
        ref: `refs/heads/${branchName}`,
        sha: commit.sha
      });

      const fullPt = doc.curve.find((p) => p.targetPct === 100);
      const prTitle = `[Curve] ${doc.gpu.model}${countSuffix} (${doc.gpu.backend}, ${doc.gpu.powerCapBucket})`;
      const prBody = [
        `Automated PGP-signed anonymous submission via PGPMint Benchmark Relay (\`PGPMint ${doc.appVersion}\`).`,
        '',
        '| Metric | Value |',
        '|---|---|',
        `| GPU | \`${doc.gpu.model}\` (x${doc.gpu.count}) |`,
        `| Backend / Kernel | \`${doc.gpu.backend}\` / \`${doc.gpu.kernelVersion}\` |`,
        `| OS / Arch | \`${doc.environment.osVersion}\` (\`${doc.environment.arch}\`) |`,
        `| Power Limit | \`${doc.gpu.powerLimitEnforcedW.toFixed(1)} W\` (\`${doc.gpu.powerCapBucket}\`) |`,
        `| Settled 100% | \`${fullPt?.actualGhps.toFixed(3) ?? '-'} GH/s\` @ \`${fullPt?.powerMedianW.toFixed(2) ?? '-'} W\` (\`${fullPt?.mhpw.toFixed(2) ?? '-'} MH/W\`) |`,
        `| 60s Stability | \`${doc.stability60s.meanGhps.toFixed(3)} GH/s\` (CV \`${doc.stability60s.cvPercent.toFixed(2)}%\`, thermal throttles \`${doc.stability60s.thermalThrottleSamples}/${doc.stability60s.durationSeconds}\`) |`,
        `| Signed Commit | \`${commit.sha}\` |`,
        `| Content SHA-256 | \`${doc.contentSha256}\` |`
      ].join('\n');

      const pr = await ghApi<{ html_url: string }>(
        env, 'POST', `/repos/${owner}/${repo}/pulls`,
        {
          title: prTitle,
          head: branchName,
          base: baseBranch,
          body: prBody
        }
      );

      return jsonResponse({
        ok: true,
        pullRequestUrl: pr.html_url,
        submissionPath,
        signedCommitSha: commit.sha
      });
    } catch (err) {
      const msg = err instanceof Error ? err.message : 'Submission relay error.';
      return jsonResponse({ ok: false, error: msg }, 502);
    }
  }
};
