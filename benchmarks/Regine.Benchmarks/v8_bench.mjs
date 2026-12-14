// Real V8 14.6 (Node.js) benchmark harness for head-to-head comparison with Regine (.NET 10 / 11)
import fs from 'node:fs';

const config = JSON.parse(fs.readFileSync(0, 'utf8').replace(/^\uFEFF/, ''));
const { corpus, corpusUnicode, workloads, mode } = config;

// Create 8 distinct string copies (same content, separate V8 HeapString objects) to avoid RegExpResultsCache illusions
function makeRing(str) {
  const arr = [];
  for (let i = 0; i < 8; i++) {
    // Force distinct string allocation in V8
    arr.push(('x' + str).slice(1));
  }
  return arr;
}

const corpusRing = makeRing(corpus);
const corpusUniRing = makeRing(corpusUnicode);

function measureNs(fn, minTimeMs = 180, warmupIters = 5) {
  for (let i = 0; i < warmupIters; i++) fn();

  // Calibrate iterations per batch
  let iters = 1;
  while (true) {
    const t0 = process.hrtime.bigint();
    for (let i = 0; i < iters; i++) fn();
    const dtNs = Number(process.hrtime.bigint() - t0);
    if (dtNs >= 15_000_000) { // >= 15ms calibration
      const target = Math.max(1, Math.round((iters * minTimeMs * 1_000_000) / Math.max(dtNs, 1)));
      iters = Math.min(target, 5_000_000);
      break;
    }
    if (iters >= 1_000_000) break;
    iters *= 4;
  }

  // Run 5 batches and take median
  const samples = [];
  for (let b = 0; b < 5; b++) {
    const t0 = process.hrtime.bigint();
    for (let i = 0; i < iters; i++) fn();
    const dtNs = Number(process.hrtime.bigint() - t0);
    samples.push(dtNs / iters);
  }
  samples.sort((a, b) => a - b);
  return samples[2];
}

const results = [];

for (const w of workloads) {
  const useUni = w.Name === 'UnicodeGreek';
  const ring = useUni ? corpusUniRing : corpusRing;
  const shortRing = makeRing(w.ShortInput);

  if (mode === 'cold-uncached') {
    // True uncached first run: vary a harmless empty non-capturing prefix or fresh RegExp with --no-compilation-cache
    // Note: V8's RegExpCache keys strictly on exact (source, flags). To guarantee ZERO cache hits on every iteration,
    // we pre-generate distinct equivalent pattern strings using unique whitespace-free no-op prefixes like `(?:)`?
    // Wait: let's test BOTH exact same pattern with `--no-compilation-cache` (passed via CLI flag) AND verify whether V8 caches it!
    // Actually in V8, RegExpCache is a separate Isolate table NOT disabled by --no-compilation-cache!
    // To truly defeat V8's internal RegExpCache without changing regex semantics or compile cost, we pre-build 2048
    // patterns with `(?:)`? No, `(?:)` adds 4 chars to parse. Even cleaner: V8's RegExpCache size is 1024 entries (kMaxCacheSize=128 in some versions).
    // If we cycle through a batch or use unique comment-free pattern? Actually let's check:
    // For cold first run, we measure the VERY FIRST execution of `new RegExp(w.Pattern, w.Flags).exec(input)` once per fresh pattern!
    // To get accurate nanosecond timing without cache hits, wrap with 256 unique dummy patterns? No — better:
    // Measure 128 iterations where each iteration uses `w.Pattern` with a tiny unique suffix that never runs, OR even fairer:
    // Measure a single fresh invocation? No, 1 invocation has timer noise.
    // BEST WAY: flush V8's RegExpCache between iterations using 200 distinct dummy patterns, OR measure `new RegExp` with
    // `--no-compilation-cache` AND also measure cached `new RegExp`! Wait: let's measure true first run in a clean isolated batch
    // where all 14 patterns are run ONCE cold (median over 5 fresh node runs? Or flush cache between each run!).
    // Flushing V8's RegExpCache (size 128) is just compiling 150 tiny dummy patterns outside the timer!
    const input = w.IsRedos ? w.ShortInput : ring[0];
    if (w.IsRedos) {
      // Single timed run for ReDoS (V8 backtracks exponentially unless experimental linear flag is on!)
      const t0 = process.hrtime.bigint();
      const re = new RegExp(w.Pattern, w.Flags);
      const m = re.exec(input);
      const dtNs = Number(process.hrtime.bigint() - t0);
      results.push({ Name: w.Name, Ns: dtNs, Check: m ? m.index : -1 });
      continue;
    }

    // Age out V8's internal CompilationCacheRegExp via 3x major GC before each cold sample!
    let checkVal = -1;
    const samples = [];
    for (let s = 0; s < 15; s++) {
      if (typeof global.gc === 'function') {
        global.gc(); global.gc(); global.gc();
      }
      const patCopy = ('_' + w.Pattern).slice(1);
      const t0 = process.hrtime.bigint();
      const re = new RegExp(patCopy, w.Flags);
      const m = re.exec(input);
      const dtNs = Number(process.hrtime.bigint() - t0);
      checkVal = m ? m.index : -1;
      samples.push(dtNs);
    }
    samples.sort((a, b) => a - b);
    results.push({ Name: w.Name, Ns: samples[Math.floor(samples.length / 2)], Check: checkVal });
  }
  else if (mode === 'cold-cached') {
    // Repeated construction hitting V8's built-in RegExp compilation cache + exec!
    const input = w.IsRedos ? w.ShortInput : ring[0];
    if (w.IsRedos) {
      results.push({ Name: w.Name, Ns: -1, Check: -1 });
      continue;
    }
    let idx = 0;
    let checkVal = -1;
    const ns = measureNs(() => {
      const re = new RegExp(w.Pattern, w.Flags);
      const m = re.exec(ring[idx++ & 7]);
      checkVal = m ? m.index : -1;
    }, 120, 10);
    results.push({ Name: w.Name, Ns: ns, Check: checkVal });
  }
  else if (mode === 'hot-search') {
    // Repeated runs reusing compiled RegExp (single match search on 45KB corpus!)
    if (w.IsRedos) {
      const re = new RegExp(w.Pattern, w.Flags);
      const t0 = process.hrtime.bigint();
      const m = re.exec(w.ShortInput);
      const dtNs = Number(process.hrtime.bigint() - t0);
      results.push({ Name: w.Name, Ns: dtNs, Check: m ? m.index : -1 });
      continue;
    }
    const re = new RegExp(w.Pattern, w.Flags);
    let idx = 0;
    let checkVal = -1;
    const ns = measureNs(() => {
      const m = re.exec(ring[idx++ & 7]);
      checkVal = m ? m.index : -1;
    }, 150, 20);
    results.push({ Name: w.Name, Ns: ns, Check: checkVal });
  }
  else if (mode === 'hot-test-short') {
    // Repeated short-string validation (reusing compiled RegExp, pure dispatch + match latency!)
    if (w.IsRedos) {
      results.push({ Name: w.Name, Ns: -1, Check: -1 });
      continue;
    }
    const re = new RegExp(w.Pattern, w.Flags);
    let idx = 0;
    let checkVal = 0;
    const ns = measureNs(() => {
      checkVal = re.test(shortRing[idx++ & 7]) ? 1 : 0;
    }, 120, 50);
    results.push({ Name: w.Name, Ns: ns, Check: checkVal });
  }
  else if (mode === 'hot-count-all') {
    // Repeated global match-all count across the entire 45KB corpus!
    if (!w.GlobalCount) continue;
    const gFlags = w.Flags.includes('g') ? w.Flags : w.Flags + 'g';
    const re = new RegExp(w.Pattern, gFlags);
    let idx = 0;
    let checkVal = 0;
    const ns = measureNs(() => {
      const s = ring[idx++ & 7];
      re.lastIndex = 0;
      let count = 0;
      while (re.exec(s) !== null) count++;
      checkVal = count;
    }, 150, 10);
    results.push({ Name: w.Name, Ns: ns, Check: checkVal });
  }
}

process.stdout.write(JSON.stringify({ v8: process.versions.v8, node: process.version, results }));
