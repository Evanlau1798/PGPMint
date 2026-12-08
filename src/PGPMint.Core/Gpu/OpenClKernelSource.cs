using System.Numerics;
using System.Text;
using PGPMint.Core.Crypto;
using PGPMint.Core.Search;

namespace PGPMint.Core.Gpu;

public static class OpenClKernelSource
{
    public const string KernelVersion = "opencl-sha1-four-v10";

    private static readonly string[] PhaseMixExpressions =
    {
        "bitselect(d, c, b)",
        "b ^ c ^ d",
        "bitselect(b, c, b ^ d)",
        "b ^ c ^ d"
    };

    public static string BuildFourKeyOpenCl(bool useByValueSchedule = true, bool enableNvidiaImadOffload = false)
    {
        uint[] templateFixed = Sha1ScheduleHelper.TemplateFixedSchedule;
        uint[] masks = Sha1ScheduleHelper.TimestampMasks;
        TimestampXorPlan xorPlan = Sha1ScheduleHelper.SharedXorPlan;
        string schedAccessor = useByValueSchedule ? "sched." : "sched->";
        string schedParamDecl = useByValueSchedule ? "const ScheduleParam sched" : "__constant ScheduleParam *sched";
        string stepNextExpr = enableNvidiaImadOffload
            ? "((s).e + (mix) + rotate((s).a, 5u)) * one + (word)"
            : "((s).e + (mix) + rotate((s).a, 5u)) + (word)";

        var sb = new StringBuilder(40_960);
        sb.AppendLine($"typedef struct {{ uint w[{Sha1ScheduleHelper.ScheduleRounds * 4}]; uint k[4]; }} ScheduleParam;");
        sb.AppendLine($"typedef struct {{ uint header[4]; uint bloom[{PatternPlan.BloomWordCount}]; uint rules[{PatternPlan.MaxRules * 4}]; }} RuleParam;");
        sb.AppendLine("typedef struct { uint a, b, c, d, e; } Sha1State;");
        sb.AppendLine();
        sb.AppendLine("#define MIX0(b, c, d) bitselect((d), (c), (b))");
        sb.AppendLine("#define MIX1(b, c, d) ((b) ^ (c) ^ (d))");
        sb.AppendLine("#define MIX2(b, c, d) bitselect((b), (c), (b) ^ (d))");
        sb.AppendLine("#define MIX3(b, c, d) ((b) ^ (c) ^ (d))");
        sb.AppendLine("inline uint rev_nibbles(uint v) {");
        sb.AppendLine("    const uint bs = ((v & 0x000000ffu) << 24) | ((v & 0x0000ff00u) << 8) | ((v & 0x00ff0000u) >> 8) | ((v & 0xff000000u) >> 24);");
        sb.AppendLine("    return ((bs & 0x0f0f0f0fu) << 4) | ((bs & 0xf0f0f0f0u) >> 4);");
        sb.AppendLine("}");
        sb.AppendLine("inline bool check_ext_lut(__constant uint *lut, uint w) {");
        sb.AppendLine("    if (lut[0] != 0xffffffffu && (((lut[0] >> (w & 15u)) & (lut[0] >> (16u + ((w >> 4) & 15u))) & 1u) == 0u)) return false;");
        sb.AppendLine("    if (lut[1] != 0xffffffffu && (((lut[1] >> ((w >> 8) & 15u)) & (lut[1] >> (16u + ((w >> 12) & 15u))) & 1u) == 0u)) return false;");
        sb.AppendLine("    if (lut[2] != 0xffffffffu && (((lut[2] >> ((w >> 16) & 15u)) & (lut[2] >> (16u + ((w >> 20) & 15u))) & 1u) == 0u)) return false;");
        sb.AppendLine("    if (lut[3] != 0xffffffffu && (((lut[3] >> ((w >> 24) & 15u)) & (lut[3] >> (16u + ((w >> 28) & 15u))) & 1u) == 0u)) return false;");
        sb.AppendLine("    return true;");
        sb.AppendLine("}");
        sb.AppendLine("#define STEP(s, word, mix) do { \\");
        sb.AppendLine("    const uint b = (s).b, c = (s).c, d = (s).d; \\");
        sb.AppendLine($"    const uint next = {stepNextExpr}; \\");
        sb.AppendLine("    (s).e = d; (s).d = c; (s).c = rotate(b, 30u); \\");
        sb.AppendLine("    (s).b = (s).a; (s).a = next; \\");
        sb.AppendLine("} while (0)");
        sb.AppendLine();
        sb.AppendLine($"__kernel void search({schedParamDecl}, __global uint *matches,");
        sb.AppendLine("                     uint first, uint count, uint maskLow, uint targetLow, uint maskHigh, uint targetHigh, uint capacity, uint resultMode,");
        sb.AppendLine("                     __constant RuleParam *ruleTable) {");
        sb.AppendLine("    const uint stride = get_global_size(0);");
        if (enableNvidiaImadOffload)
        {
            sb.AppendLine("    const uint one = (resultMode == 0xffffffffu) ? first : 1u;");
        }
        sb.AppendLine("    const uint targetLowNoK3 = rotate(targetLow - 0xc3d2e1f0u, 2u) - 0xca62c1d6u;");
        sb.AppendLine("    const uint targetHighNoK3 = rotate(targetHigh - 0x10325476u, 2u) - 0xca62c1d6u;");
        sb.AppendLine("    const uint ruleCount = ruleTable->header[0];");
        sb.AppendLine("    const uint commonLowMask = ruleTable->header[1];");
        sb.AppendLine("    const uint headerFlags = ruleTable->header[2];");
        sb.AppendLine("    const uint sliceBounds = ruleTable->header[3];");
        sb.AppendLine("    const uint filterFlags = headerFlags & 0xffffu;");
        sb.AppendLine("    const uint pureHighNibMask = headerFlags >> 16;");
        sb.AppendLine("    const uint pureHighEnd = sliceBounds & 0xffu;");
        sb.AppendLine("    const uint broadEnd = (sliceBounds >> 8) & 0xffu;");
        sb.AppendLine("    const uint broadNibMask = sliceBounds >> 16;");
        sb.AppendLine("    #pragma unroll 1");
        sb.AppendLine("    for (uint offset = get_global_id(0); offset < count; offset += stride) {");

        EmitSha1Body(sb, templateFixed, masks, xorPlan, schedAccessor, includeMultiRule: true);

        sb.AppendLine("    }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    internal static string BuildFourKeySingleRuleKernelOnly(bool useByValueSchedule = true, bool enableNvidiaImadOffload = false)
    {
        uint[] templateFixed = Sha1ScheduleHelper.TemplateFixedSchedule;
        uint[] masks = Sha1ScheduleHelper.TimestampMasks;
        TimestampXorPlan xorPlan = Sha1ScheduleHelper.SharedXorPlan;
        string schedAccessor = useByValueSchedule ? "sched." : "sched->";
        string schedParamDecl = useByValueSchedule ? "const ScheduleParam sched" : "__constant ScheduleParam *sched";

        var sb = new StringBuilder(32_768);
        sb.AppendLine($"__kernel void search_single({schedParamDecl}, __global uint *matches,");
        sb.AppendLine("                            uint first, uint count, uint maskLow, uint targetLow, uint maskHigh, uint targetHigh, uint capacity, uint resultMode) {");
        sb.AppendLine("    const uint stride = get_global_size(0);");
        if (enableNvidiaImadOffload)
        {
            sb.AppendLine("    const uint one = (resultMode == 0xffffffffu) ? first : 1u;");
        }
        sb.AppendLine("    const uint targetLowNoK3 = rotate(targetLow - 0xc3d2e1f0u, 2u) - 0xca62c1d6u;");
        sb.AppendLine("    const uint targetHighNoK3 = rotate(targetHigh - 0x10325476u, 2u) - 0xca62c1d6u;");
        sb.AppendLine("    #pragma unroll 1");
        sb.AppendLine("    for (uint offset = get_global_id(0); offset < count; offset += stride) {");

        EmitSha1Body(sb, templateFixed, masks, xorPlan, schedAccessor, includeMultiRule: false);

        sb.AppendLine("    }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static void EmitSha1Body(
        StringBuilder sb,
        uint[] templateFixed,
        uint[] masks,
        TimestampXorPlan xorPlan,
        string schedAccessor,
        bool includeMultiRule)
    {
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
                sb.AppendLine($"        const uint r{shift} = rotate(ts, {shift}u);");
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
        sb.AppendLine("        const uint base5 = (shared.e + MIX0(shared.b, shared.c, shared.d)) + rotate(shared.a, 5u);");
        sb.AppendLine("        const uint c5 = rotate(shared.b, 30u);");
        for (int lane = 0; lane < 4; lane++)
        {
            sb.AppendLine($"        s{lane}.e = shared.d; s{lane}.d = shared.c; s{lane}.c = c5; s{lane}.b = shared.a; s{lane}.a = base5 + {schedAccessor}w[{5 * 4 + lane}];");
        }

        // Round 6: shares (e + Ch) and rotl(b, 30) across all 4 lanes.
        sb.AppendLine("        const uint base6 = s0.e + MIX0(s0.b, s0.c, s0.d);");
        sb.AppendLine("        const uint c6 = rotate(s0.b, 30u);");
        for (int lane = 0; lane < 4; lane++)
        {
            sb.AppendLine($"        {{ const uint nx = (base6 + rotate(s{lane}.a, 5u)) + {schedAccessor}w[{6 * 4 + lane}]; s{lane}.e = s{lane}.d; s{lane}.d = s{lane}.c; s{lane}.c = c6; s{lane}.b = s{lane}.a; s{lane}.a = nx; }}");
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
                    sb.AppendLine($"        {{ const uint a76_nk = (s{lane}.e + MIX3(s{lane}.b, s{lane}.c, s{lane}.d) + rotate(s{lane}.a, 5u)) + ({w75} ^ {tw75});");

                    if (!includeMultiRule)
                    {
                        sb.AppendLine($"          const bool lowMatches = maskLow == 0xffffffffu ? (a76_nk == targetLowNoK3) : (maskLow == 0u || (((rotate(a76_nk + {schedAccessor}k[3], 30u) + 0xc3d2e1f0u) & maskLow) == targetLow));");
                        sb.AppendLine("          if (lowMatches) {");
                        sb.AppendLine("              bool highMatches = true;");
                        sb.AppendLine("              if (maskHigh != 0u) {");
                        sb.AppendLine($"                  const uint a76 = a76_nk + {schedAccessor}k[3];");
                        sb.AppendLine($"                  const uint c76 = rotate(s{lane}.b, 30u);");
                        sb.AppendLine($"                  const uint tw76 = {tw76Expr};");
                        sb.AppendLine($"                  const uint a77_nk = (s{lane}.d + MIX3(s{lane}.a, c76, s{lane}.c) + rotate(a76, 5u)) + ({w76} ^ tw76);");
                        sb.AppendLine($"                  highMatches = maskHigh == 0xffffffffu ? (a77_nk == targetHighNoK3) : (((rotate(a77_nk + {schedAccessor}k[3], 30u) + 0x10325476u) & maskHigh) == targetHigh);");
                        sb.AppendLine("              }");
                        sb.AppendLine("              if (highMatches) {");
                        sb.AppendLine($"                  __global uint *out = matches + {lane}u * (capacity + 1u);");
                        sb.AppendLine("                  const uint index = resultMode != 0u ? atomic_cmpxchg(out, 0u, 1u) : atomic_inc(out);");
                        sb.AppendLine("                  if (index < capacity) out[1u + index] = ts;");
                        sb.AppendLine("              }");
                        sb.AppendLine("          } }");
                        continue;
                    }

                    sb.AppendLine("          bool matched = false;");
                    sb.AppendLine("          if ((filterFlags & 16u) != 0u) {");
                    sb.AppendLine($"              const uint a76 = a76_nk + {schedAccessor}k[3];");
                    sb.AppendLine("              const uint h4 = rotate(a76, 30u) + 0xc3d2e1f0u;");
                    sb.AppendLine("              const uint ge10Low = h4 & ((h4 << 1u) | (h4 << 2u));");
                    sb.AppendLine("              uint lowPassMask = 0u;");
                    sb.AppendLine("              for (uint r = 0u; r < ruleCount; r++) {");
                    sb.AppendLine("                  const uint extFlags = ruleTable->bloom[r];");
                    sb.AppendLine("                  const uint ri = r * 16u;");
                    sb.AppendLine("                  bool lowOk = ((extFlags & 4u) == 0u) || ((h4 & ruleTable->rules[ri]) == ruleTable->rules[ri + 1u]);");
                    sb.AppendLine("                  if (lowOk && ((extFlags & 8u) != 0u)) { lowOk = ((ge10Low & ruleTable->rules[ri + 2u]) == 0u) && ((ge10Low & ruleTable->rules[ri + 3u]) == ruleTable->rules[ri + 3u]); }");
                    sb.AppendLine("                  if (lowOk && ((extFlags & 16u) != 0u)) { lowOk = check_ext_lut(&ruleTable->rules[ri + 8u], h4); }");
                    sb.AppendLine("                  if (lowOk) {");
                    sb.AppendLine("                      if ((extFlags & 256u) == 0u) { matched = true; break; }");
                    sb.AppendLine("                      lowPassMask |= (1u << r);");
                    sb.AppendLine("                  }");
                    sb.AppendLine("              }");
                    sb.AppendLine("              if (!matched && (lowPassMask != 0u)) {");
                    sb.AppendLine($"                  const uint c76 = rotate(s{lane}.b, 30u);");
                    sb.AppendLine($"                  const uint tw76 = {tw76Expr};");
                    sb.AppendLine($"                  const uint a77 = (s{lane}.d + MIX3(s{lane}.a, c76, s{lane}.c) + rotate(a76, 5u)) + (({w76} ^ tw76) + {schedAccessor}k[3]);");
                    sb.AppendLine("                  const uint h3 = rotate(a77, 30u) + 0x10325476u;");
                    sb.AppendLine("                  const uint ge10High = h3 & ((h3 << 1u) | (h3 << 2u));");
                    sb.AppendLine("                  const uint h4Rev = rev_nibbles(h4);");
                    sb.AppendLine("                  for (uint r = 0u; r < ruleCount; r++) {");
                    sb.AppendLine("                      if ((lowPassMask & (1u << r)) == 0u) continue;");
                    sb.AppendLine("                      const uint extFlags = ruleTable->bloom[r];");
                    sb.AppendLine("                      const uint ri = r * 16u;");
                    sb.AppendLine("                      const uint sMode = extFlags & 3u;");
                    sb.AppendLine("                      bool highOk;");
                    sb.AppendLine("                      if (sMode == 1u) { highOk = (h3 == h4); }");
                    sb.AppendLine("                      else if (sMode == 2u) { highOk = (h3 == h4Rev); }");
                    sb.AppendLine("                      else {");
                    sb.AppendLine("                          highOk = ((extFlags & 32u) == 0u) || ((h3 & ruleTable->rules[ri + 4u]) == ruleTable->rules[ri + 5u]);");
                    sb.AppendLine("                          if (highOk && ((extFlags & 64u) != 0u)) { highOk = ((ge10High & ruleTable->rules[ri + 6u]) == 0u) && ((ge10High & ruleTable->rules[ri + 7u]) == ruleTable->rules[ri + 7u]); }");
                    sb.AppendLine("                          if (highOk && ((extFlags & 128u) != 0u)) { highOk = check_ext_lut(&ruleTable->rules[ri + 12u], h3); }");
                    sb.AppendLine("                      }");
                    sb.AppendLine("                      if (highOk) { matched = true; break; }");
                    sb.AppendLine("                  }");
                    sb.AppendLine("              }");
                    sb.AppendLine("          } else if (ruleCount == 1u) {");
                    sb.AppendLine($"              const bool lowMatches = maskLow == 0xffffffffu ? (a76_nk == targetLowNoK3) : (maskLow == 0u || (((rotate(a76_nk + {schedAccessor}k[3], 30u) + 0xc3d2e1f0u) & maskLow) == targetLow));");
                    sb.AppendLine("              if (lowMatches) {");
                    sb.AppendLine("                  bool highMatches = true;");
                    sb.AppendLine("                  if (maskHigh != 0u) {");
                    sb.AppendLine($"                      const uint a76 = a76_nk + {schedAccessor}k[3];");
                    sb.AppendLine($"                      const uint c76 = rotate(s{lane}.b, 30u);");
                    sb.AppendLine($"                      const uint tw76 = {tw76Expr};");
                    sb.AppendLine($"                      const uint a77_nk = (s{lane}.d + MIX3(s{lane}.a, c76, s{lane}.c) + rotate(a76, 5u)) + ({w76} ^ tw76);");
                    sb.AppendLine($"                      highMatches = maskHigh == 0xffffffffu ? (a77_nk == targetHighNoK3) : (((rotate(a77_nk + {schedAccessor}k[3], 30u) + 0x10325476u) & maskHigh) == targetHigh);");
                    sb.AppendLine("                  }");
                    sb.AppendLine("                  matched = highMatches;");
                    sb.AppendLine("              }");
                    sb.AppendLine("          } else {");
                    sb.AppendLine($"              const uint a76 = a76_nk + {schedAccessor}k[3];");
                    sb.AppendLine("              const uint h4 = rotate(a76, 30u) + 0xc3d2e1f0u;");
                    sb.AppendLine("              bool broadLowOk = false;");
                    sb.AppendLine("              if (broadEnd > pureHighEnd) {");
                    sb.AppendLine("                  const bool nibOk = ((filterFlags & 4u) == 0u) || (((broadNibMask >> (h4 >> 28)) & 1u) != 0u);");
                    sb.AppendLine("                  if (nibOk) {");
                    sb.AppendLine("                      for (uint r = pureHighEnd; r < broadEnd; r++) {");
                    sb.AppendLine("                          if ((h4 & ruleTable->rules[r * 4u]) == ruleTable->rules[r * 4u + 1u]) { broadLowOk = true; break; }");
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
                    sb.AppendLine("                      candidateOk = (((ruleTable->bloom[bh1 >> 5] >> (bh1 & 31u)) & (ruleTable->bloom[bh2 >> 5] >> (bh2 & 31u)) & 1u) != 0u);");
                    sb.AppendLine("                  }");
                    sb.AppendLine("                  if (candidateOk) {");
                    sb.AppendLine("                      for (uint r = broadEnd; r < ruleCount; r++) {");
                    sb.AppendLine("                          if ((h4 & ruleTable->rules[r * 4u]) == ruleTable->rules[r * 4u + 1u]) { narrowLowOk = true; break; }");
                    sb.AppendLine("                      }");
                    sb.AppendLine("                  }");
                    sb.AppendLine("              }");
                    sb.AppendLine("              if ((pureHighEnd > 0u) || broadLowOk || narrowLowOk) {");
                    sb.AppendLine($"                  const uint c76 = rotate(s{lane}.b, 30u);");
                    sb.AppendLine($"                  const uint tw76 = {tw76Expr};");
                    sb.AppendLine($"                  const uint a77 = (s{lane}.d + MIX3(s{lane}.a, c76, s{lane}.c) + rotate(a76, 5u)) + (({w76} ^ tw76) + {schedAccessor}k[3]);");
                    sb.AppendLine("                  const uint h3 = rotate(a77, 30u) + 0x10325476u;");
                    sb.AppendLine("                  if ((pureHighEnd > 0u) && (((filterFlags & 8u) == 0u) || (((pureHighNibMask >> (h3 >> 28)) & 1u) != 0u))) {");
                    sb.AppendLine("                      for (uint r = 0u; r < pureHighEnd; r++) {");
                    sb.AppendLine("                          const uint ri = r * 4u;");
                    sb.AppendLine("                          if ((h3 & ruleTable->rules[ri + 2u]) == ruleTable->rules[ri + 3u]) { matched = true; break; }");
                    sb.AppendLine("                      }");
                    sb.AppendLine("                  }");
                    sb.AppendLine("                  if (!matched && broadLowOk) {");
                    sb.AppendLine("                      for (uint r = pureHighEnd; r < broadEnd; r++) {");
                    sb.AppendLine("                          const uint ri = r * 4u;");
                    sb.AppendLine("                          if (((h4 & ruleTable->rules[ri]) == ruleTable->rules[ri + 1u]) && ((h3 & ruleTable->rules[ri + 2u]) == ruleTable->rules[ri + 3u])) { matched = true; break; }");
                    sb.AppendLine("                      }");
                    sb.AppendLine("                  }");
                    sb.AppendLine("                  if (!matched && narrowLowOk) {");
                    sb.AppendLine("                      for (uint r = broadEnd; r < ruleCount; r++) {");
                    sb.AppendLine("                          const uint ri = r * 4u;");
                    sb.AppendLine("                          if (((h4 & ruleTable->rules[ri]) == ruleTable->rules[ri + 1u]) && ((h3 & ruleTable->rules[ri + 2u]) == ruleTable->rules[ri + 3u])) { matched = true; break; }");
                    sb.AppendLine("                      }");
                    sb.AppendLine("                  }");
                    sb.AppendLine("              }");
                    sb.AppendLine("          }");
                    sb.AppendLine("          if (matched) {");
                    sb.AppendLine($"              __global uint *out = matches + {lane}u * (capacity + 1u);");
                    sb.AppendLine("              const uint index = resultMode != 0u ? atomic_cmpxchg(out, 0u, 1u) : atomic_inc(out);");
                    sb.AppendLine("              if (index < capacity) out[1u + index] = ts;");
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
    }

    internal static string BuildSpecializedMultiRuleKernelOnly(PatternPlan plan, bool useByValueSchedule = true, bool enableNvidiaImadOffload = false)
    {
        if (plan.HasExtendedPredicates)
        {
            return BuildExtendedSpecializedKernelOnly(plan, useByValueSchedule, enableNvidiaImadOffload);
        }

        uint[] templateFixed = Sha1ScheduleHelper.TemplateFixedSchedule;
        uint[] masks = Sha1ScheduleHelper.TimestampMasks;
        TimestampXorPlan xorPlan = Sha1ScheduleHelper.SharedXorPlan;
        string schedAccessor = useByValueSchedule ? "sched." : "sched->";
        string schedParamDecl = useByValueSchedule ? "const ScheduleParam sched" : "__constant ScheduleParam *sched";

        KeyIdRule[] rules = plan.Rules;
        KeyIdRule[] pureHigh = rules.Where(static r => r.MaskLow == 0u).ToArray();
        KeyIdRule[] fullLow = rules.Where(static r => r.MaskLow == 0xFFFFFFFFu).ToArray();
        KeyIdRule[] partialLow = rules.Where(static r => r.MaskLow != 0u && r.MaskLow != 0xFFFFFFFFu).ToArray();

        bool needsH4 = partialLow.Length > 0;
        bool anyRuleNeedsH3 = rules.Any(static r => r.MaskHigh != 0u);
        bool pureNeedsCookedH3 = pureHigh.Any(static r => r.MaskHigh != 0u && r.MaskHigh != 0xFFFFFFFFu);

        static uint FoldNoK3(uint targetWord, uint iv) =>
            unchecked(BitOperations.RotateLeft(unchecked(targetWord - iv), 2) - 0xCA62C1D6u);

        var sb = new StringBuilder(49_152);
        sb.AppendLine($"__kernel void search_jit({schedParamDecl}, __global uint *matches,");
        sb.AppendLine("                         uint first, uint count, uint maskLow, uint targetLow, uint maskHigh, uint targetHigh, uint capacity, uint resultMode) {");
        sb.AppendLine("    const uint stride = get_global_size(0);");
        if (enableNvidiaImadOffload)
        {
            sb.AppendLine("    const uint one = (resultMode == 0xffffffffu) ? first : 1u;");
        }
        sb.AppendLine("    #pragma unroll 1");
        sb.AppendLine("    for (uint offset = get_global_id(0); offset < count; offset += stride) {");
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
            if (m == 0u || emittedMasks.Contains(m)) return;
            if (BitOperations.IsPow2(m))
            {
                int shift = BitOperations.TrailingZeroCount(m);
                sb.AppendLine($"        const uint r{shift} = rotate(ts, {shift}u);");
                emittedMasks.Add(m);
                return;
            }
            TimestampXorStep step = xorSteps[m];
            EnsureMaskEmitted(step.LeftMask);
            EnsureMaskEmitted(step.RightMask);
            sb.AppendLine($"        const uint {MaskVarName(m)} = {MaskVarName(step.LeftMask)} ^ {MaskVarName(step.RightMask)};");
            emittedMasks.Add(m);
        }

        sb.AppendLine("        const uint base5 = (shared.e + MIX0(shared.b, shared.c, shared.d)) + rotate(shared.a, 5u);");
        sb.AppendLine("        const uint c5 = rotate(shared.b, 30u);");
        for (int lane = 0; lane < 4; lane++)
        {
            sb.AppendLine($"        s{lane}.e = shared.d; s{lane}.d = shared.c; s{lane}.c = c5; s{lane}.b = shared.a; s{lane}.a = base5 + {schedAccessor}w[{5 * 4 + lane}];");
        }

        sb.AppendLine("        const uint base6 = s0.e + MIX0(s0.b, s0.c, s0.d);");
        sb.AppendLine("        const uint c6 = rotate(s0.b, 30u);");
        for (int lane = 0; lane < 4; lane++)
        {
            sb.AppendLine($"        {{ const uint nx = (base6 + rotate(s{lane}.a, 5u)) + {schedAccessor}w[{6 * 4 + lane}]; s{lane}.e = s{lane}.d; s{lane}.d = s{lane}.c; s{lane}.c = c6; s{lane}.b = s{lane}.a; s{lane}.a = nx; }}");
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
                string tw76Expr = "0u";
                if (anyRuleNeedsH3)
                {
                    uint rem76 = masks[76];
                    var terms76 = new List<string>(4);
                    while (rem76 != 0u)
                    {
                        uint bit = rem76 & (~rem76 + 1u);
                        rem76 ^= bit;
                        EnsureMaskEmitted(bit);
                        terms76.Add(MaskVarName(bit));
                    }
                    tw76Expr = string.Join(" ^ ", terms76);
                }

                static string HighCheckExpr(KeyIdRule r, string h3Var) =>
                    r.MaskHigh == 0u
                        ? "1"
                        : r.MaskHigh == 0xFFFFFFFFu
                            ? $"(a77_nk == 0x{FoldNoK3(r.TargetHigh, 0x10325476u):x8}u)"
                            : $"(({h3Var} & 0x{r.MaskHigh:x8}u) == 0x{r.TargetHigh:x8}u)";

                KeyIdRule[][] lowGroups = fullLow.Length > 0
                    ? new[] { fullLow }.Concat(
                        partialLow
                            .GroupBy(static r => r.MaskLow)
                            .OrderByDescending(static g => BitOperations.PopCount(g.Key))
                            .Select(static g => g.ToArray()))
                        .ToArray()
                    : partialLow
                        .GroupBy(static r => r.MaskLow)
                        .OrderByDescending(static g => BitOperations.PopCount(g.Key))
                        .Select(static g => g.ToArray())
                        .ToArray();

                for (int lane = 0; lane < 4; lane++)
                {
                    string w75 = $"{schedAccessor}w[{75 * 4 + lane}]";
                    string w76 = $"{schedAccessor}w[{76 * 4 + lane}]";
                    sb.AppendLine($"        {{ const uint a76_nk = (s{lane}.e + MIX3(s{lane}.b, s{lane}.c, s{lane}.d) + rotate(s{lane}.a, 5u)) + ({w75} ^ {tw75});");
                    sb.AppendLine("          uint matched = 0u;");

                    bool computedA76 = false;
                    if (needsH4 || pureHigh.Length > 0)
                    {
                        sb.AppendLine($"          const uint a76 = a76_nk + {schedAccessor}k[3];");
                        computedA76 = true;
                    }
                    if (needsH4)
                    {
                        sb.AppendLine("          const uint h4 = rotate(a76, 30u) + 0xc3d2e1f0u;");
                    }

                    bool computedA77 = false;
                    bool computedH3 = false;
                    if (pureHigh.Length > 0)
                    {
                        sb.AppendLine($"          const uint c76 = rotate(s{lane}.b, 30u);");
                        sb.AppendLine($"          const uint a77_nk = (s{lane}.d + MIX3(s{lane}.a, c76, s{lane}.c) + rotate(a76, 5u)) + ({w76} ^ ({tw76Expr}));");
                        computedA77 = true;
                        if (pureNeedsCookedH3)
                        {
                            sb.AppendLine($"          const uint h3 = rotate(a77_nk + {schedAccessor}k[3], 30u) + 0x10325476u;");
                            computedH3 = true;
                        }
                        string pureExpr = string.Join(" | ", pureHigh.Select(static r => HighCheckExpr(r, "h3")));
                        sb.AppendLine($"          matched = (uint)(({pureExpr}) != 0);");
                    }

                    foreach (KeyIdRule[] grp in lowGroups)
                    {
                        bool isFullLowGrp = grp[0].MaskLow == 0xFFFFFFFFu;
                        uint mLow = grp[0].MaskLow;
                        sb.Append("          { ");
                        if (!isFullLowGrp)
                        {
                            sb.Append($"const uint hm = h4 & 0x{mLow:x8}u; ");
                        }

                        var gateTerms = new List<string>(grp.Length);
                        foreach (KeyIdRule r in grp)
                        {
                            gateTerms.Add(isFullLowGrp
                                ? $"(a76_nk == 0x{FoldNoK3(r.TargetLow, 0xC3D2E1F0u):x8}u)"
                                : $"(hm == 0x{r.TargetLow:x8}u)");
                        }
                        string gateExpr = $"({string.Join(" | ", gateTerms.Distinct())}) != 0";
                        sb.AppendLine($"if ({gateExpr}) {{");

                        bool grpNeedsA77 = grp.Any(static r => r.MaskHigh != 0u);
                        bool grpNeedsCookedH3 = grp.Any(static r => r.MaskHigh != 0u && r.MaskHigh != 0xFFFFFFFFu);
                        if (grpNeedsA77 && !computedA77)
                        {
                            if (!computedA76)
                            {
                                sb.AppendLine($"              const uint a76 = a76_nk + {schedAccessor}k[3];");
                            }
                            sb.AppendLine($"              const uint c76 = rotate(s{lane}.b, 30u);");
                            sb.AppendLine($"              const uint a77_nk = (s{lane}.d + MIX3(s{lane}.a, c76, s{lane}.c) + rotate(a76, 5u)) + ({w76} ^ ({tw76Expr}));");
                        }
                        if (grpNeedsCookedH3 && !computedH3)
                        {
                            sb.AppendLine($"              const uint h3 = rotate(a77_nk + {schedAccessor}k[3], 30u) + 0x10325476u;");
                        }

                        if (grp.Length == 1)
                        {
                            sb.AppendLine($"              matched |= (uint)(({HighCheckExpr(grp[0], "h3")}) != 0);");
                        }
                        else
                        {
                            var bodyTerms = new List<string>(grp.Length);
                            foreach (KeyIdRule r in grp)
                            {
                                string lc = isFullLowGrp
                                    ? $"(a76_nk == 0x{FoldNoK3(r.TargetLow, 0xC3D2E1F0u):x8}u)"
                                    : $"(hm == 0x{r.TargetLow:x8}u)";
                                bodyTerms.Add(r.MaskHigh == 0u ? lc : $"({lc} & {HighCheckExpr(r, "h3")})");
                            }
                            sb.AppendLine($"              matched |= (uint)(({string.Join(" | ", bodyTerms)}) != 0);");
                        }
                        sb.AppendLine("          } }");
                    }

                    sb.AppendLine("          if (matched != 0u) {");
                    sb.AppendLine($"              __global uint *out = matches + {lane}u * (capacity + 1u);");
                    sb.AppendLine("              const uint index = resultMode != 0u ? atomic_cmpxchg(out, 0u, 1u) : atomic_inc(out);");
                    sb.AppendLine("              if (index < capacity) out[1u + index] = ts;");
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

    private static string BuildExtendedSpecializedKernelOnly(PatternPlan plan, bool useByValueSchedule, bool enableNvidiaImadOffload = false)
    {
        uint[] templateFixed = Sha1ScheduleHelper.TemplateFixedSchedule;
        uint[] masks = Sha1ScheduleHelper.TimestampMasks;
        TimestampXorPlan xorPlan = Sha1ScheduleHelper.SharedXorPlan;
        string schedAccessor = useByValueSchedule ? "sched." : "sched->";
        string schedParamDecl = useByValueSchedule ? "const ScheduleParam sched" : "__constant ScheduleParam *sched";

        KeyIdRule[] rules = plan.Rules;
        bool anyRuleNeedsH3 = rules.Any(static r => r.NeedsHighHalfCheck);
        bool anyRuleNeedsLowH4 = rules.Any(static r =>
            r.StructureMode != KeyIdStructureMode.None || r.MaskLow != 0u ||
            r.DecLowMask88 != 0u || r.AlphaLowMask88 != 0u || r.HasCustomLutLow);
        bool anyNeedsLowSwar = rules.Any(static r => r.DecLowMask88 != 0u || r.AlphaLowMask88 != 0u);
        bool anyNeedsPalindrome = rules.Any(static r => r.StructureMode == KeyIdStructureMode.Palindrome);

        static string BuildWordPredicateExpr(KeyIdRule r, string wVar, string ge10Var, bool isLow)
        {
            var terms = new List<string>(8);
            uint fixedMask = isLow ? r.MaskLow : r.MaskHigh;
            uint fixedTarget = isLow ? r.TargetLow : r.TargetHigh;
            uint dec88 = isLow ? r.DecLowMask88 : r.DecHighMask88;
            uint alpha88 = isLow ? r.AlphaLowMask88 : r.AlphaHighMask88;
            bool hasLut = isLow ? r.HasCustomLutLow : r.HasCustomLutHigh;

            if (fixedMask == 0xFFFFFFFFu)
            {
                terms.Add($"({wVar} == 0x{fixedTarget:x8}u)");
            }
            else if (fixedMask != 0u)
            {
                terms.Add($"(({wVar} & 0x{fixedMask:x8}u) == 0x{fixedTarget:x8}u)");
            }

            if (dec88 != 0u)
            {
                terms.Add($"(({ge10Var} & 0x{dec88:x8}u) == 0u)");
            }

            if (alpha88 != 0u)
            {
                terms.Add($"(({ge10Var} & 0x{alpha88:x8}u) == 0x{alpha88:x8}u)");
            }

            if (hasLut)
            {
                ReadOnlySpan<ushort> nibs = r.NibbleMasksSpan;
                int startPos = isLow ? 8 : 0;
                for (int offset = 0; offset < 8; offset++)
                {
                    ushort allowed = nibs[startPos + offset];
                    if (allowed == 0xFFFF || BitOperations.PopCount(allowed) == 1 || allowed == 0x03FF || allowed == 0xFC00)
                    {
                        continue;
                    }

                    int shift = (7 - offset) * 4;
                    string nibVal = shift == 0 ? $"({wVar} & 15u)" : $"(({wVar} >> {shift}u) & 15u)";
                    terms.Add($"(((0x{allowed:x4}u >> {nibVal}) & 1u) != 0u)");
                }
            }

            return terms.Count == 0 ? string.Empty : string.Join(" && ", terms);
        }

        var sb = new StringBuilder(49_152);
        sb.AppendLine($"__kernel void search_jit({schedParamDecl}, __global uint *matches,");
        sb.AppendLine("                         uint first, uint count, uint maskLow, uint targetLow, uint maskHigh, uint targetHigh, uint capacity, uint resultMode) {");
        sb.AppendLine("    const uint stride = get_global_size(0);");
        if (enableNvidiaImadOffload)
        {
            sb.AppendLine("    const uint one = (resultMode == 0xffffffffu) ? first : 1u;");
        }
        sb.AppendLine("    #pragma unroll 1");
        sb.AppendLine("    for (uint offset = get_global_id(0); offset < count; offset += stride) {");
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
            if (m == 0u || emittedMasks.Contains(m)) return;
            if (BitOperations.IsPow2(m))
            {
                int shift = BitOperations.TrailingZeroCount(m);
                sb.AppendLine($"        const uint r{shift} = rotate(ts, {shift}u);");
                emittedMasks.Add(m);
                return;
            }
            TimestampXorStep step = xorSteps[m];
            EnsureMaskEmitted(step.LeftMask);
            EnsureMaskEmitted(step.RightMask);
            sb.AppendLine($"        const uint {MaskVarName(m)} = {MaskVarName(step.LeftMask)} ^ {MaskVarName(step.RightMask)};");
            emittedMasks.Add(m);
        }

        sb.AppendLine("        const uint base5 = (shared.e + MIX0(shared.b, shared.c, shared.d)) + rotate(shared.a, 5u);");
        sb.AppendLine("        const uint c5 = rotate(shared.b, 30u);");
        for (int lane = 0; lane < 4; lane++)
        {
            sb.AppendLine($"        s{lane}.e = shared.d; s{lane}.d = shared.c; s{lane}.c = c5; s{lane}.b = shared.a; s{lane}.a = base5 + {schedAccessor}w[{5 * 4 + lane}];");
        }

        sb.AppendLine("        const uint base6 = s0.e + MIX0(s0.b, s0.c, s0.d);");
        sb.AppendLine("        const uint c6 = rotate(s0.b, 30u);");
        for (int lane = 0; lane < 4; lane++)
        {
            sb.AppendLine($"        {{ const uint nx = (base6 + rotate(s{lane}.a, 5u)) + {schedAccessor}w[{6 * 4 + lane}]; s{lane}.e = s{lane}.d; s{lane}.d = s{lane}.c; s{lane}.c = c6; s{lane}.b = s{lane}.a; s{lane}.a = nx; }}");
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
                string tw76Expr = "0u";
                if (anyRuleNeedsH3)
                {
                    uint rem76 = masks[76];
                    var terms76 = new List<string>(4);
                    while (rem76 != 0u)
                    {
                        uint bit = rem76 & (~rem76 + 1u);
                        rem76 ^= bit;
                        EnsureMaskEmitted(bit);
                        terms76.Add(MaskVarName(bit));
                    }
                    tw76Expr = string.Join(" ^ ", terms76);
                }

                for (int lane = 0; lane < 4; lane++)
                {
                    string w75 = $"{schedAccessor}w[{75 * 4 + lane}]";
                    string w76 = $"{schedAccessor}w[{76 * 4 + lane}]";
                    sb.AppendLine($"        {{ const uint a76_nk = (s{lane}.e + MIX3(s{lane}.b, s{lane}.c, s{lane}.d) + rotate(s{lane}.a, 5u)) + ({w75} ^ {tw75});");
                    sb.AppendLine("          uint matched = 0u;");
                    if (anyRuleNeedsLowH4 || anyRuleNeedsH3)
                    {
                        sb.AppendLine($"          const uint a76 = a76_nk + {schedAccessor}k[3];");
                    }
                    if (anyRuleNeedsLowH4)
                    {
                        sb.AppendLine("          const uint h4 = rotate(a76, 30u) + 0xc3d2e1f0u;");
                    }
                    if (anyNeedsLowSwar)
                    {
                        sb.AppendLine("          const uint ge10Low = h4 & ((h4 << 1u) | (h4 << 2u));");
                    }

                    foreach (KeyIdRule r in rules)
                    {
                        string lowExpr = BuildWordPredicateExpr(r, "h4", "ge10Low", isLow: true);
                        bool hasLow = !string.IsNullOrEmpty(lowExpr);
                        if (!r.NeedsHighHalfCheck)
                        {
                            sb.AppendLine(hasLow ? $"          if ({lowExpr}) matched = 1u;" : "          matched = 1u;");
                            continue;
                        }

                        string indent = hasLow ? "              " : "          ";
                        if (hasLow)
                        {
                            sb.AppendLine($"          if ({lowExpr}) {{");
                        }
                        else
                        {
                            sb.AppendLine("          {");
                        }

                        sb.AppendLine($"{indent}const uint c76 = rotate(s{lane}.b, 30u);");
                        sb.AppendLine($"{indent}const uint a77 = (s{lane}.d + MIX3(s{lane}.a, c76, s{lane}.c) + rotate(a76, 5u)) + (({w76} ^ ({tw76Expr})) + {schedAccessor}k[3]);");
                        sb.AppendLine($"{indent}const uint h3 = rotate(a77, 30u) + 0x10325476u;");

                        string highExpr;
                        if (r.StructureMode == KeyIdStructureMode.Twin)
                        {
                            highExpr = "(h3 == h4)";
                        }
                        else if (r.StructureMode == KeyIdStructureMode.Palindrome)
                        {
                            sb.AppendLine($"{indent}const uint bs4 = ((h4 & 0x000000ffu) << 24) | ((h4 & 0x0000ff00u) << 8) | ((h4 & 0x00ff0000u) >> 8) | ((h4 & 0xff000000u) >> 24);");
                            sb.AppendLine($"{indent}const uint h4Rev = ((bs4 & 0x0f0f0f0fu) << 4) | ((bs4 & 0xf0f0f0f0u) >> 4);");
                            highExpr = "(h3 == h4Rev)";
                        }
                        else
                        {
                            if (r.DecHighMask88 != 0u || r.AlphaHighMask88 != 0u)
                            {
                                sb.AppendLine($"{indent}const uint ge10High = h3 & ((h3 << 1u) | (h3 << 2u));");
                            }
                            highExpr = BuildWordPredicateExpr(r, "h3", "ge10High", isLow: false);
                        }

                        sb.AppendLine($"{indent}matched |= (uint)(({highExpr}) != 0);");
                        sb.AppendLine("          }");
                    }

                    sb.AppendLine("          if (matched != 0u) {");
                    sb.AppendLine($"              __global uint *out = matches + {lane}u * (capacity + 1u);");
                    sb.AppendLine("              const uint index = resultMode != 0u ? atomic_cmpxchg(out, 0u, 1u) : atomic_inc(out);");
                    sb.AppendLine("              if (index < capacity) out[1u + index] = ts;");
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
