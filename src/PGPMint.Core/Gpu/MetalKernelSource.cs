using System.Numerics;
using System.Text;
using PGPMint.Core.Crypto;
using PGPMint.Core.Search;

namespace PGPMint.Core.Gpu;

public static class MetalKernelSource
{
    public const string KernelVersion = "metal-sha1-four-v5";

    private static readonly string[] PhaseMixExpressions =
    {
        "(d ^ (b & (c ^ d)))",
        "b ^ c ^ d",
        "((b & c) | (d & (b | c)))",
        "b ^ c ^ d"
    };

    public static string BuildFourKeyMetal()
    {
        uint[] templateFixed = Sha1ScheduleHelper.TemplateFixedSchedule;
        uint[] masks = Sha1ScheduleHelper.TimestampMasks;
        TimestampXorPlan xorPlan = Sha1ScheduleHelper.SharedXorPlan;
        const string schedAccessor = "sched.";

        var sb = new StringBuilder(40_960);
        sb.AppendLine("#include <metal_stdlib>");
        sb.AppendLine("using namespace metal;");
        sb.AppendLine("inline uint rol(uint x, uint n) { return (x << n) | (x >> (32u - n)); }");
        sb.AppendLine("inline uint rev_nibbles(uint v) {");
        sb.AppendLine("    const uint bs = ((v & 0x000000ffu) << 24) | ((v & 0x0000ff00u) << 8) | ((v & 0x00ff0000u) >> 8) | ((v & 0xff000000u) >> 24);");
        sb.AppendLine("    return ((bs & 0x0f0f0f0fu) << 4) | ((bs & 0xf0f0f0f0u) >> 4);");
        sb.AppendLine("}");
        sb.AppendLine("inline bool check_ext_lut(constant uint *lut, uint w) {");
        sb.AppendLine("    if (lut[0] != 0xffffffffu && (((lut[0] >> (w & 15u)) & (lut[0] >> (16u + ((w >> 4) & 15u))) & 1u) == 0u)) return false;");
        sb.AppendLine("    if (lut[1] != 0xffffffffu && (((lut[1] >> ((w >> 8) & 15u)) & (lut[1] >> (16u + ((w >> 12) & 15u))) & 1u) == 0u)) return false;");
        sb.AppendLine("    if (lut[2] != 0xffffffffu && (((lut[2] >> ((w >> 16) & 15u)) & (lut[2] >> (16u + ((w >> 20) & 15u))) & 1u) == 0u)) return false;");
        sb.AppendLine("    if (lut[3] != 0xffffffffu && (((lut[3] >> ((w >> 24) & 15u)) & (lut[3] >> (16u + ((w >> 28) & 15u))) & 1u) == 0u)) return false;");
        sb.AppendLine("    return true;");
        sb.AppendLine("}");
        sb.AppendLine("struct DispatchParam { uint first, count, maskLow, targetLow, maskHigh, targetHigh, capacity, resultMode; };");
        sb.AppendLine($"typedef struct {{ uint header[4]; uint bloom[{PatternPlan.BloomWordCount}]; uint rules[{PatternPlan.MaxRules * 4}]; }} RuleParam;");
        sb.AppendLine($"typedef struct {{ uint w[{Sha1ScheduleHelper.ScheduleRounds * 4}]; uint k[4]; RuleParam ruleTable; }} ScheduleParam;");
        sb.AppendLine("typedef struct { uint a, b, c, d, e; } Sha1State;");
        sb.AppendLine();
        sb.AppendLine("#define MIX0(b, c, d) ((d) ^ ((b) & ((c) ^ (d))))");
        sb.AppendLine("#define MIX1(b, c, d) ((b) ^ (c) ^ (d))");
        sb.AppendLine("#define MIX2(b, c, d) (((b) & (c)) | ((d) & ((b) | (c))))");
        sb.AppendLine("#define MIX3(b, c, d) ((b) ^ (c) ^ (d))");
        sb.AppendLine("#define STEP(s, word, mix) do { \\");
        sb.AppendLine("    const uint b = (s).b, c = (s).c, d = (s).d; \\");
        sb.AppendLine("    const uint next = ((s).e + (mix) + rol((s).a, 5u)) + (word); \\");
        sb.AppendLine("    (s).e = d; (s).d = c; (s).c = rol(b, 30u); \\");
        sb.AppendLine("    (s).b = (s).a; (s).a = next; \\");
        sb.AppendLine("} while (0)");
        sb.AppendLine();
        sb.AppendLine("kernel void search(constant ScheduleParam &sched [[buffer(0)]], device atomic_uint *matches [[buffer(1)]],");
        sb.AppendLine("                   constant DispatchParam &p [[buffer(2)]], uint gid [[thread_position_in_grid]], uint stride [[threads_per_grid]]) {");
        sb.AppendLine("    const uint first = p.first, count = p.count, maskLow = p.maskLow, targetLow = p.targetLow;");
        sb.AppendLine("    const uint maskHigh = p.maskHigh, targetHigh = p.targetHigh, capacity = p.capacity, resultMode = p.resultMode;");
        sb.AppendLine("    const uint targetLowNoK3 = rol(targetLow - 0xc3d2e1f0u, 2u) - 0xca62c1d6u;");
        sb.AppendLine("    const uint targetHighNoK3 = rol(targetHigh - 0x10325476u, 2u) - 0xca62c1d6u;");
        sb.AppendLine("    const uint ruleCount = sched.ruleTable.header[0];");
        sb.AppendLine("    const uint commonLowMask = sched.ruleTable.header[1];");
        sb.AppendLine("    const uint headerFlags = sched.ruleTable.header[2];");
        sb.AppendLine("    const uint sliceBounds = sched.ruleTable.header[3];");
        sb.AppendLine("    const uint filterFlags = headerFlags & 0xffffu;");
        sb.AppendLine("    const uint pureHighNibMask = headerFlags >> 16;");
        sb.AppendLine("    const uint pureHighEnd = sliceBounds & 0xffu;");
        sb.AppendLine("    const uint broadEnd = (sliceBounds >> 8) & 0xffu;");
        sb.AppendLine("    const uint broadNibMask = sliceBounds >> 16;");
        sb.AppendLine("    #pragma unroll 1");
        sb.AppendLine("    for (uint offset = gid; offset < count; offset += stride) {");
        sb.AppendLine("        const uint ts = first + offset;");
        sb.AppendLine("        Sha1State shared = {0x67452301u, 0xefcdab89u, 0x98badcfeu, 0x10325476u, 0xc3d2e1f0u};");

        for (int t = 0; t < 5; t++)
        {
            string mix = PhaseMixExpressions[t / 20];
            string word = t == 1 ? $"(ts + {schedAccessor}k[0])" : $"0x{templateFixed[t]:x8}u";
            sb.AppendLine($"        STEP(shared, {word}, {mix});");
        }

        sb.AppendLine("        Sha1State s0 = shared, s1 = shared, s2 = shared, s3 = shared;");

        var emittedMasks = new HashSet<uint> { 1u };
        var xorSteps = xorPlan.Steps.ToDictionary(step => step.ResultMask);
        void EnsureMaskEmitted(uint m)
        {
            if (m == 0u || emittedMasks.Contains(m))
            {
                return;
            }

            if (BitOperations.IsPow2(m))
            {
                int shift = BitOperations.TrailingZeroCount(m);
                sb.AppendLine($"        const uint r{shift} = rol(ts, {shift}u);");
                emittedMasks.Add(m);
                return;
            }

            TimestampXorStep step = xorSteps[m];
            EnsureMaskEmitted(step.LeftMask);
            EnsureMaskEmitted(step.RightMask);
            sb.AppendLine($"        const uint {MaskVarName(m)} = {MaskVarName(step.LeftMask)} ^ {MaskVarName(step.RightMask)};");
            emittedMasks.Add(m);
        }

        // Round 5: shares (e + Ch + rotl(a, 5)) and rotl(b, 30) across all 4 lanes.
        sb.AppendLine("        const uint base5 = (shared.e + MIX0(shared.b, shared.c, shared.d)) + rol(shared.a, 5u);");
        sb.AppendLine("        const uint c5 = rol(shared.b, 30u);");
        for (int lane = 0; lane < 4; lane++)
        {
            sb.AppendLine($"        s{lane}.e = shared.d; s{lane}.d = shared.c; s{lane}.c = c5; s{lane}.b = shared.a; s{lane}.a = base5 + {schedAccessor}w[{5 * 4 + lane}];");
        }

        // Round 6: shares (e + Ch) and rotl(b, 30) across all 4 lanes.
        sb.AppendLine("        const uint base6 = s0.e + MIX0(s0.b, s0.c, s0.d);");
        sb.AppendLine("        const uint c6 = rol(s0.b, 30u);");
        for (int lane = 0; lane < 4; lane++)
        {
            sb.AppendLine($"        {{ const uint nx = (base6 + rol(s{lane}.a, 5u)) + {schedAccessor}w[{6 * 4 + lane}]; s{lane}.e = s{lane}.d; s{lane}.d = s{lane}.c; s{lane}.c = c6; s{lane}.b = s{lane}.a; s{lane}.a = nx; }}");
        }

        for (int t = 7; t < Sha1ScheduleHelper.ScheduleRounds - 1; t++)
        {
            int phase = t / 20;
            string mix = PhaseMixExpressions[phase];
            uint mask = masks[t];
            EnsureMaskEmitted(mask);

            if (t == 75)
            {
                string tw75 = MaskVarName(masks[75]);
                uint mask76Remaining = masks[76];
                var tw76Terms = new List<string>(4);
                while (mask76Remaining != 0u)
                {
                    uint bit = mask76Remaining & (~mask76Remaining + 1u);
                    mask76Remaining ^= bit;
                    EnsureMaskEmitted(bit);
                    tw76Terms.Add(MaskVarName(bit));
                }
                string tw76Expr = string.Join(" ^ ", tw76Terms);
                for (int lane = 0; lane < 4; lane++)
                {
                    string w75 = $"{schedAccessor}w[{75 * 4 + lane}]";
                    string w76 = $"{schedAccessor}w[{76 * 4 + lane}]";
                    sb.AppendLine($"        {{ const uint a76_nk = (s{lane}.e + MIX3(s{lane}.b, s{lane}.c, s{lane}.d) + rol(s{lane}.a, 5u)) + ({w75} ^ {tw75});");
                    sb.AppendLine("          bool matched = false;");
                    sb.AppendLine("          if ((filterFlags & 16u) != 0u) {");
                    sb.AppendLine($"              const uint a76 = a76_nk + {schedAccessor}k[3];");
                    sb.AppendLine("              const uint h4 = rol(a76, 30u) + 0xc3d2e1f0u;");
                    sb.AppendLine("              const uint ge10Low = h4 & ((h4 << 1u) | (h4 << 2u));");
                    sb.AppendLine("              uint lowPassMask = 0u;");
                    sb.AppendLine("              for (uint r = 0u; r < ruleCount; r++) {");
                    sb.AppendLine("                  const uint extFlags = sched.ruleTable.bloom[r];");
                    sb.AppendLine("                  const uint ri = r * 16u;");
                    sb.AppendLine("                  bool lowOk = ((extFlags & 4u) == 0u) || ((h4 & sched.ruleTable.rules[ri]) == sched.ruleTable.rules[ri + 1u]);");
                    sb.AppendLine("                  if (lowOk && ((extFlags & 8u) != 0u)) { lowOk = ((ge10Low & sched.ruleTable.rules[ri + 2u]) == 0u) && ((ge10Low & sched.ruleTable.rules[ri + 3u]) == sched.ruleTable.rules[ri + 3u]); }");
                    sb.AppendLine("                  if (lowOk && ((extFlags & 16u) != 0u)) { lowOk = check_ext_lut(&sched.ruleTable.rules[ri + 8u], h4); }");
                    sb.AppendLine("                  if (lowOk) {");
                    sb.AppendLine("                      if ((extFlags & 256u) == 0u) { matched = true; break; }");
                    sb.AppendLine("                      lowPassMask |= (1u << r);");
                    sb.AppendLine("                  }");
                    sb.AppendLine("              }");
                    sb.AppendLine("              if (!matched && (lowPassMask != 0u)) {");
                    sb.AppendLine($"                  const uint c76 = rol(s{lane}.b, 30u);");
                    sb.AppendLine($"                  const uint tw76 = {tw76Expr};");
                    sb.AppendLine($"                  const uint a77 = (s{lane}.d + MIX3(s{lane}.a, c76, s{lane}.c) + rol(a76, 5u)) + (({w76} ^ tw76) + {schedAccessor}k[3]);");
                    sb.AppendLine("                  const uint h3 = rol(a77, 30u) + 0x10325476u;");
                    sb.AppendLine("                  const uint ge10High = h3 & ((h3 << 1u) | (h3 << 2u));");
                    sb.AppendLine("                  const uint h4Rev = rev_nibbles(h4);");
                    sb.AppendLine("                  for (uint r = 0u; r < ruleCount; r++) {");
                    sb.AppendLine("                      if ((lowPassMask & (1u << r)) == 0u) continue;");
                    sb.AppendLine("                      const uint extFlags = sched.ruleTable.bloom[r];");
                    sb.AppendLine("                      const uint ri = r * 16u;");
                    sb.AppendLine("                      const uint sMode = extFlags & 3u;");
                    sb.AppendLine("                      bool highOk;");
                    sb.AppendLine("                      if (sMode == 1u) { highOk = (h3 == h4); }");
                    sb.AppendLine("                      else if (sMode == 2u) { highOk = (h3 == h4Rev); }");
                    sb.AppendLine("                      else {");
                    sb.AppendLine("                          highOk = ((extFlags & 32u) == 0u) || ((h3 & sched.ruleTable.rules[ri + 4u]) == sched.ruleTable.rules[ri + 5u]);");
                    sb.AppendLine("                          if (highOk && ((extFlags & 64u) != 0u)) { highOk = ((ge10High & sched.ruleTable.rules[ri + 6u]) == 0u) && ((ge10High & sched.ruleTable.rules[ri + 7u]) == sched.ruleTable.rules[ri + 7u]); }");
                    sb.AppendLine("                          if (highOk && ((extFlags & 128u) != 0u)) { highOk = check_ext_lut(&sched.ruleTable.rules[ri + 12u], h3); }");
                    sb.AppendLine("                      }");
                    sb.AppendLine("                      if (highOk) { matched = true; break; }");
                    sb.AppendLine("                  }");
                    sb.AppendLine("              }");
                    sb.AppendLine("          } else if (ruleCount == 1u) {");
                    sb.AppendLine($"              const bool lowMatches = maskLow == 0xffffffffu ? (a76_nk == targetLowNoK3) : (maskLow == 0u || (((rol(a76_nk + {schedAccessor}k[3], 30u) + 0xc3d2e1f0u) & maskLow) == targetLow));");
                    sb.AppendLine("              if (lowMatches) {");
                    sb.AppendLine("                  bool highMatches = true;");
                    sb.AppendLine("                  if (maskHigh != 0u) {");
                    sb.AppendLine($"                      const uint a76 = a76_nk + {schedAccessor}k[3];");
                    sb.AppendLine($"                      const uint c76 = rol(s{lane}.b, 30u);");
                    sb.AppendLine($"                      const uint tw76 = {tw76Expr};");
                    sb.AppendLine($"                      const uint a77_nk = (s{lane}.d + MIX3(s{lane}.a, c76, s{lane}.c) + rol(a76, 5u)) + ({w76} ^ tw76);");
                    sb.AppendLine($"                      highMatches = maskHigh == 0xffffffffu ? (a77_nk == targetHighNoK3) : (((rol(a77_nk + {schedAccessor}k[3], 30u) + 0x10325476u) & maskHigh) == targetHigh);");
                    sb.AppendLine("                  }");
                    sb.AppendLine("                  matched = highMatches;");
                    sb.AppendLine("              }");
                    sb.AppendLine("          } else {");
                    sb.AppendLine($"              const uint a76 = a76_nk + {schedAccessor}k[3];");
                    sb.AppendLine("              const uint h4 = rol(a76, 30u) + 0xc3d2e1f0u;");
                    sb.AppendLine("              bool broadLowOk = false;");
                    sb.AppendLine("              if (broadEnd > pureHighEnd) {");
                    sb.AppendLine("                  const bool nibOk = ((filterFlags & 4u) == 0u) || (((broadNibMask >> (h4 >> 28)) & 1u) != 0u);");
                    sb.AppendLine("                  if (nibOk) {");
                    sb.AppendLine("                      for (uint r = pureHighEnd; r < broadEnd; r++) {");
                    sb.AppendLine("                          if ((h4 & sched.ruleTable.rules[r * 4u]) == sched.ruleTable.rules[r * 4u + 1u]) { broadLowOk = true; break; }");
                    sb.AppendLine("                      }");
                    sb.AppendLine("                  }");
                    sb.AppendLine("              }");
                    sb.AppendLine("              bool narrowLowOk = false;");
                    sb.AppendLine("              if (ruleCount > broadEnd) {");
                    sb.AppendLine("                  bool candidateOk = true;");
                    sb.AppendLine("                  if ((filterFlags & 2u) != 0u) {");
                    sb.AppendLine("                      const uint key = h4 & commonLowMask;");
                    sb.AppendLine($"                      const uint bh1 = (key * 0x{PatternPlan.BloomHashMul1:x8}u) >> 22;");
                    sb.AppendLine($"                      const uint bh2 = (key * 0x{PatternPlan.BloomHashMul2:x8}u) >> 22;");
                    sb.AppendLine("                      candidateOk = (((sched.ruleTable.bloom[bh1 >> 5] >> (bh1 & 31u)) & (sched.ruleTable.bloom[bh2 >> 5] >> (bh2 & 31u)) & 1u) != 0u);");
                    sb.AppendLine("                  }");
                    sb.AppendLine("                  if (candidateOk) {");
                    sb.AppendLine("                      for (uint r = broadEnd; r < ruleCount; r++) {");
                    sb.AppendLine("                          if ((h4 & sched.ruleTable.rules[r * 4u]) == sched.ruleTable.rules[r * 4u + 1u]) { narrowLowOk = true; break; }");
                    sb.AppendLine("                      }");
                    sb.AppendLine("                  }");
                    sb.AppendLine("              }");
                    sb.AppendLine("              if ((pureHighEnd > 0u) || broadLowOk || narrowLowOk) {");
                    sb.AppendLine($"                  const uint c76 = rol(s{lane}.b, 30u);");
                    sb.AppendLine($"                  const uint tw76 = {tw76Expr};");
                    sb.AppendLine($"                  const uint a77 = (s{lane}.d + MIX3(s{lane}.a, c76, s{lane}.c) + rol(a76, 5u)) + (({w76} ^ tw76) + {schedAccessor}k[3]);");
                    sb.AppendLine("                  const uint h3 = rol(a77, 30u) + 0x10325476u;");
                    sb.AppendLine("                  if ((pureHighEnd > 0u) && (((filterFlags & 8u) == 0u) || (((pureHighNibMask >> (h3 >> 28)) & 1u) != 0u))) {");
                    sb.AppendLine("                      for (uint r = 0u; r < pureHighEnd; r++) {");
                    sb.AppendLine("                          const uint ri = r * 4u;");
                    sb.AppendLine("                          if ((h3 & sched.ruleTable.rules[ri + 2u]) == sched.ruleTable.rules[ri + 3u]) { matched = true; break; }");
                    sb.AppendLine("                      }");
                    sb.AppendLine("                  }");
                    sb.AppendLine("                  if (!matched && broadLowOk) {");
                    sb.AppendLine("                      for (uint r = pureHighEnd; r < broadEnd; r++) {");
                    sb.AppendLine("                          const uint ri = r * 4u;");
                    sb.AppendLine("                          if (((h4 & sched.ruleTable.rules[ri]) == sched.ruleTable.rules[ri + 1u]) && ((h3 & sched.ruleTable.rules[ri + 2u]) == sched.ruleTable.rules[ri + 3u])) { matched = true; break; }");
                    sb.AppendLine("                      }");
                    sb.AppendLine("                  }");
                    sb.AppendLine("                  if (!matched && narrowLowOk) {");
                    sb.AppendLine("                      for (uint r = broadEnd; r < ruleCount; r++) {");
                    sb.AppendLine("                          const uint ri = r * 4u;");
                    sb.AppendLine("                          if (((h4 & sched.ruleTable.rules[ri]) == sched.ruleTable.rules[ri + 1u]) && ((h3 & sched.ruleTable.rules[ri + 2u]) == sched.ruleTable.rules[ri + 3u])) { matched = true; break; }");
                    sb.AppendLine("                      }");
                    sb.AppendLine("                  }");
                    sb.AppendLine("              }");
                    sb.AppendLine("          }");
                    sb.AppendLine("          if (matched) {");
                    sb.AppendLine($"              device atomic_uint *out = matches + {lane}u * (capacity + 1u);");
                    sb.AppendLine("              const uint index = resultMode != 0u ? atomic_exchange_explicit(out, 1u, memory_order_relaxed) : atomic_fetch_add_explicit(out, 1u, memory_order_relaxed);");
                    sb.AppendLine("              if (index < capacity) atomic_store_explicit(out + 1u + index, ts, memory_order_relaxed);");
                    sb.AppendLine("          } }");
                }
                continue;
            }

            for (int lane = 0; lane < 4; lane++)
            {
                string baseExpr = t is 14 or 15
                    ? $"0x{templateFixed[t]:x8}u"
                    : $"{schedAccessor}w[{t * 4 + lane}]";
                string wordExpr = mask == 0u
                    ? baseExpr
                    : $"(({baseExpr} ^ {MaskVarName(mask)}) + {schedAccessor}k[{phase}])";
                sb.AppendLine($"        STEP(s{lane}, {wordExpr}, {mix});");
            }
        }

        sb.AppendLine("    }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string MaskVarName(uint mask) =>
        mask == 1u
            ? "ts"
            : BitOperations.IsPow2(mask)
                ? $"r{BitOperations.TrailingZeroCount(mask)}"
                : $"tw_{mask:x8}";
}
