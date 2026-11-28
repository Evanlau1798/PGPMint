using System.Numerics;
using System.Text;
using PGPMint.Core.Crypto;
using PGPMint.Core.Search;

namespace PGPMint.Core.Gpu;

public static class DirectComputeShaderSource
{
    public const string KernelVersion = "d3d11-sha1-four-v8";
    public const int ThreadGroupSize = 128;

    private static readonly string[] PhaseMixExpressions =
    {
        "(d ^ (b & (c ^ d)))",
        "(b ^ c ^ d)",
        "(b ^ ((b ^ c) & (b ^ d)))",
        "(b ^ c ^ d)"
    };

    private static readonly string[] LaneComponents = { "x", "y", "z", "w" };

    public static string BuildFourKeyHlsl()
    {
        uint[] templateFixed = Sha1ScheduleHelper.TemplateFixedSchedule;
        uint[] masks = Sha1ScheduleHelper.TimestampMasks;
        TimestampXorPlan xorPlan = Sha1ScheduleHelper.SharedXorPlan;

        var sb = new StringBuilder(40_960);
        sb.AppendLine("struct Sha1State { uint a; uint b; uint c; uint d; uint e; };");
        sb.AppendLine();
        sb.AppendLine("#define ROTL(x, n) (((x) << (n)) | ((x) >> (32u - (n))))");
        sb.AppendLine("#define MIX0(b, c, d) ((d) ^ ((b) & ((c) ^ (d))))");
        sb.AppendLine("#define MIX3(b, c, d) ((b) ^ (c) ^ (d))");
        sb.AppendLine("#define STEP(s, word, mix) { \\");
        sb.AppendLine("    uint b = (s).b, c = (s).c, d = (s).d; \\");
        sb.AppendLine("    uint next = ((s).e + (mix) + ROTL((s).a, 5u)) + (word); \\");
        sb.AppendLine("    (s).e = d; (s).d = c; (s).c = ROTL(b, 30u); \\");
        sb.AppendLine("    (s).b = (s).a; (s).a = next; \\");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("cbuffer SearchParams : register(b0)");
        sb.AppendLine("{");
        sb.AppendLine("    uint firstTimestamp;");
        sb.AppendLine("    uint count;");
        sb.AppendLine("    uint maskLow;");
        sb.AppendLine("    uint targetLow;");
        sb.AppendLine("    uint maskHigh;");
        sb.AppendLine("    uint targetHigh;");
        sb.AppendLine("    uint capacity;");
        sb.AppendLine("    uint totalThreads;");
        sb.AppendLine("    uint resultMode;");
        sb.AppendLine("    uint targetLowNoK3;");
        sb.AppendLine("    uint2 _pad;");
        sb.AppendLine("};");
        sb.AppendLine();
        sb.AppendLine("cbuffer KeySchedule : register(b1)");
        sb.AppendLine("{");
        sb.AppendLine($"    uint4 blocks[{Sha1ScheduleHelper.ScheduleRounds}];");
        sb.AppendLine("    uint4 phaseK;");
        sb.AppendLine("};");
        sb.AppendLine();
        sb.AppendLine("cbuffer RuleTable : register(b2)");
        sb.AppendLine("{");
        sb.AppendLine("    uint4 ruleHeader;");
        sb.AppendLine($"    uint4 bloom[{PatternPlan.BloomWordCount / 4}];");
        sb.AppendLine($"    uint4 rules[{PatternPlan.MaxRules}];");
        sb.AppendLine("};");
        sb.AppendLine();
        sb.AppendLine("RWStructuredBuffer<uint> matches : register(u0);");
        sb.AppendLine();
        sb.AppendLine("uint LoadBloomBit(uint bh)");
        sb.AppendLine("{");
        sb.AppendLine("    uint wordIdx = bh >> 5;");
        sb.AppendLine("    uint4 vec = bloom[wordIdx >> 2];");
        sb.AppendLine("    uint comp = wordIdx & 3u;");
        sb.AppendLine("    uint word = comp < 2u ? (comp == 0u ? vec.x : vec.y) : (comp == 2u ? vec.z : vec.w);");
        sb.AppendLine("    return (word >> (bh & 31u)) & 1u;");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("uint LoadExtFlags(uint r)");
        sb.AppendLine("{");
        sb.AppendLine("    uint4 vec = bloom[r >> 2];");
        sb.AppendLine("    uint comp = r & 3u;");
        sb.AppendLine("    return comp < 2u ? (comp == 0u ? vec.x : vec.y) : (comp == 2u ? vec.z : vec.w);");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("uint RevNibbles(uint v)");
        sb.AppendLine("{");
        sb.AppendLine("    uint bs = ((v & 0x000000FFu) << 24) | ((v & 0x0000FF00u) << 8) | ((v & 0x00FF0000u) >> 8) | ((v & 0xFF000000u) >> 24);");
        sb.AppendLine("    return ((bs & 0x0F0F0F0Fu) << 4) | ((bs & 0xF0F0F0F0u) >> 4);");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine("bool CheckExtLut(uint4 lut, uint w)");
        sb.AppendLine("{");
        sb.AppendLine("    if (lut.x != 0xffffffffu && (((lut.x >> (w & 15u)) & (lut.x >> (16u + ((w >> 4) & 15u))) & 1u) == 0u)) return false;");
        sb.AppendLine("    if (lut.y != 0xffffffffu && (((lut.y >> ((w >> 8) & 15u)) & (lut.y >> (16u + ((w >> 12) & 15u))) & 1u) == 0u)) return false;");
        sb.AppendLine("    if (lut.z != 0xffffffffu && (((lut.z >> ((w >> 16) & 15u)) & (lut.z >> (16u + ((w >> 20) & 15u))) & 1u) == 0u)) return false;");
        sb.AppendLine("    if (lut.w != 0xffffffffu && (((lut.w >> ((w >> 24) & 15u)) & (lut.w >> (16u + ((w >> 28) & 15u))) & 1u) == 0u)) return false;");
        sb.AppendLine("    return true;");
        sb.AppendLine("}");
        sb.AppendLine();
        sb.AppendLine($"[numthreads({ThreadGroupSize}, 1, 1)]");
        sb.AppendLine("void CSMain(uint3 dispatchThreadId : SV_DispatchThreadID)");
        sb.AppendLine("{");
        sb.AppendLine("    uint ruleCount = ruleHeader.x;");
        sb.AppendLine("    uint commonLowMask = ruleHeader.y;");
        sb.AppendLine("    uint filterFlags = ruleHeader.z & 0xffffu;");
        sb.AppendLine("    uint pureHighNibMask = ruleHeader.z >> 16;");
        sb.AppendLine("    uint pureHighEnd = ruleHeader.w & 0xffu;");
        sb.AppendLine("    uint broadEnd = (ruleHeader.w >> 8) & 0xffu;");
        sb.AppendLine("    uint broadNibMask = ruleHeader.w >> 16;");
        sb.AppendLine("    uint targetHighNoK3 = ROTL(targetHigh - 0x10325476u, 2u) - 0xca62c1d6u;");
        sb.AppendLine("    for (uint offset = dispatchThreadId.x; offset < count; offset += totalThreads)");
        sb.AppendLine("    {");
        sb.AppendLine("        uint timestamp = firstTimestamp + offset;");
        sb.AppendLine("        Sha1State sharedState = { 0x67452301u, 0xefcdab89u, 0x98badcfeu, 0x10325476u, 0xc3d2e1f0u };");

        for (int t = 0; t < 5; t++)
        {
            string mix = PhaseMixExpressions[t / 20];
            string wordExpr = t == 1 ? "(timestamp + phaseK.x)" : $"0x{templateFixed[t]:x8}u";
            sb.AppendLine($"        STEP(sharedState, {wordExpr}, {mix});");
        }

        sb.AppendLine("        Sha1State s0 = sharedState, s1 = sharedState, s2 = sharedState, s3 = sharedState;");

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
                sb.AppendLine($"        uint r{shift} = ROTL(timestamp, {shift}u);");
                emittedMasks.Add(m);
                return;
            }

            TimestampXorStep step = xorSteps[m];
            EnsureMaskEmitted(step.LeftMask);
            EnsureMaskEmitted(step.RightMask);
            sb.AppendLine($"        uint {MaskVarName(m)} = {MaskVarName(step.LeftMask)} ^ {MaskVarName(step.RightMask)};");
            emittedMasks.Add(m);
        }

        // Round 5: shares (e + Ch + rotl(a, 5)) and rotl(b, 30) across all 4 lanes.
        sb.AppendLine("        uint base5 = (sharedState.e + MIX0(sharedState.b, sharedState.c, sharedState.d)) + ROTL(sharedState.a, 5u);");
        sb.AppendLine("        uint c5 = ROTL(sharedState.b, 30u);");
        for (int lane = 0; lane < 4; lane++)
        {
            string comp = LaneComponents[lane];
            sb.AppendLine($"        s{lane}.e = sharedState.d; s{lane}.d = sharedState.c; s{lane}.c = c5; s{lane}.b = sharedState.a; s{lane}.a = base5 + blocks[5].{comp};");
        }

        // Round 6: shares (e + Ch) and rotl(b, 30) across all 4 lanes.
        sb.AppendLine("        uint base6 = s0.e + MIX0(s0.b, s0.c, s0.d);");
        sb.AppendLine("        uint c6 = ROTL(s0.b, 30u);");
        for (int lane = 0; lane < 4; lane++)
        {
            string comp = LaneComponents[lane];
            sb.AppendLine($"        {{ uint nx = (base6 + ROTL(s{lane}.a, 5u)) + blocks[6].{comp}; s{lane}.e = s{lane}.d; s{lane}.d = s{lane}.c; s{lane}.c = c6; s{lane}.b = s{lane}.a; s{lane}.a = nx; }}");
        }

        for (int t = 7; t < Sha1ScheduleHelper.ScheduleRounds - 1; t++)
        {
            int phase = t / 20;
            string mix = PhaseMixExpressions[phase];
            string kComp = LaneComponents[phase];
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
                    string comp = LaneComponents[lane];
                    sb.AppendLine($"        {{ uint a76_nk = (s{lane}.e + MIX3(s{lane}.b, s{lane}.c, s{lane}.d) + ROTL(s{lane}.a, 5u)) + (blocks[75].{comp} ^ {tw75});");
                    sb.AppendLine("          bool matched = false;");
                    sb.AppendLine("          [branch] if ((filterFlags & 16u) != 0u) {");
                    sb.AppendLine("              uint a76 = a76_nk + phaseK.w;");
                    sb.AppendLine("              uint h4 = ROTL(a76, 30u) + 0xc3d2e1f0u;");
                    sb.AppendLine("              uint ge10Low = h4 & ((h4 << 1u) | (h4 << 2u));");
                    sb.AppendLine("              uint lowPassMask = 0u;");
                    sb.AppendLine("              [loop] for (uint r = 0u; r < ruleCount; r++) {");
                    sb.AppendLine("                  uint extFlags = LoadExtFlags(r);");
                    sb.AppendLine("                  uint4 w0 = rules[r * 4u];");
                    sb.AppendLine("                  bool lowOk = ((extFlags & 4u) == 0u) || ((h4 & w0.x) == w0.y);");
                    sb.AppendLine("                  if (lowOk && ((extFlags & 8u) != 0u)) { lowOk = ((ge10Low & w0.z) == 0u) && ((ge10Low & w0.w) == w0.w); }");
                    sb.AppendLine("                  if (lowOk && ((extFlags & 16u) != 0u)) { lowOk = CheckExtLut(rules[r * 4u + 2u], h4); }");
                    sb.AppendLine("                  if (lowOk) {");
                    sb.AppendLine("                      if ((extFlags & 256u) == 0u) { matched = true; break; }");
                    sb.AppendLine("                      lowPassMask |= (1u << r);");
                    sb.AppendLine("                  }");
                    sb.AppendLine("              }");
                    sb.AppendLine("              [branch] if (!matched && (lowPassMask != 0u)) {");
                    sb.AppendLine($"                  uint c76 = ROTL(s{lane}.b, 30u);");
                    sb.AppendLine($"                  uint tw76 = {tw76Expr};");
                    sb.AppendLine($"                  uint a77 = (s{lane}.d + MIX3(s{lane}.a, c76, s{lane}.c) + ROTL(a76, 5u)) + ((blocks[76].{comp} ^ tw76) + phaseK.w);");
                    sb.AppendLine("                  uint h3 = ROTL(a77, 30u) + 0x10325476u;");
                    sb.AppendLine("                  uint ge10High = h3 & ((h3 << 1u) | (h3 << 2u));");
                    sb.AppendLine("                  uint h4Rev = RevNibbles(h4);");
                    sb.AppendLine("                  [loop] for (uint r = 0u; r < ruleCount; r++) {");
                    sb.AppendLine("                      if ((lowPassMask & (1u << r)) == 0u) continue;");
                    sb.AppendLine("                      uint extFlags = LoadExtFlags(r);");
                    sb.AppendLine("                      uint sMode = extFlags & 3u;");
                    sb.AppendLine("                      bool highOk;");
                    sb.AppendLine("                      if (sMode == 1u) { highOk = (h3 == h4); }");
                    sb.AppendLine("                      else if (sMode == 2u) { highOk = (h3 == h4Rev); }");
                    sb.AppendLine("                      else {");
                    sb.AppendLine("                          uint4 w1 = rules[r * 4u + 1u];");
                    sb.AppendLine("                          highOk = ((extFlags & 32u) == 0u) || ((h3 & w1.x) == w1.y);");
                    sb.AppendLine("                          if (highOk && ((extFlags & 64u) != 0u)) { highOk = ((ge10High & w1.z) == 0u) && ((ge10High & w1.w) == w1.w); }");
                    sb.AppendLine("                          if (highOk && ((extFlags & 128u) != 0u)) { highOk = CheckExtLut(rules[r * 4u + 3u], h3); }");
                    sb.AppendLine("                      }");
                    sb.AppendLine("                      if (highOk) { matched = true; break; }");
                    sb.AppendLine("                  }");
                    sb.AppendLine("              }");
                    sb.AppendLine("          } else [branch] if (ruleCount == 1u) {");
                    sb.AppendLine("              bool lowMatches = maskLow == 0xffffffffu ? (a76_nk == targetLowNoK3) : (maskLow == 0u || (((ROTL(a76_nk + phaseK.w, 30u) + 0xc3d2e1f0u) & maskLow) == targetLow));");
                    sb.AppendLine("              [branch] if (lowMatches) {");
                    sb.AppendLine("                  bool highMatches = true;");
                    sb.AppendLine("                  [branch] if (maskHigh != 0u) {");
                    sb.AppendLine("                      uint a76 = a76_nk + phaseK.w;");
                    sb.AppendLine($"                      uint c76 = ROTL(s{lane}.b, 30u);");
                    sb.AppendLine($"                      uint tw76 = {tw76Expr};");
                    sb.AppendLine($"                      uint a77_nk = (s{lane}.d + MIX3(s{lane}.a, c76, s{lane}.c) + ROTL(a76, 5u)) + (blocks[76].{comp} ^ tw76);");
                    sb.AppendLine("                      highMatches = maskHigh == 0xffffffffu ? (a77_nk == targetHighNoK3) : (((ROTL(a77_nk + phaseK.w, 30u) + 0x10325476u) & maskHigh) == targetHigh);");
                    sb.AppendLine("                  }");
                    sb.AppendLine("                  matched = highMatches;");
                    sb.AppendLine("              }");
                    sb.AppendLine("          } else {");
                    sb.AppendLine("              uint a76 = a76_nk + phaseK.w;");
                    sb.AppendLine("              uint h4 = ROTL(a76, 30u) + 0xc3d2e1f0u;");
                    sb.AppendLine("              bool broadLowOk = false;");
                    sb.AppendLine("              [branch] if (broadEnd > pureHighEnd) {");
                    sb.AppendLine("                  bool nibOk = ((filterFlags & 4u) == 0u) || (((broadNibMask >> (h4 >> 28)) & 1u) != 0u);");
                    sb.AppendLine("                  [branch] if (nibOk) {");
                    sb.AppendLine("                      [loop] for (uint r = pureHighEnd; r < broadEnd; r++) {");
                    sb.AppendLine("                          if ((h4 & rules[r].x) == rules[r].y) { broadLowOk = true; break; }");
                    sb.AppendLine("                      }");
                    sb.AppendLine("                  }");
                    sb.AppendLine("              }");
                    sb.AppendLine("              bool narrowLowOk = false;");
                    sb.AppendLine("              [branch] if (ruleCount > broadEnd) {");
                    sb.AppendLine("                  bool candidateOk = true;");
                    sb.AppendLine("                  [branch] if ((filterFlags & 2u) != 0u) {");
                    sb.AppendLine("                      uint key = h4 & commonLowMask;");
                    sb.AppendLine($"                      uint bh1 = (key * 0x{PatternPlan.BloomHashMul1:x8}u) >> 22;");
                    sb.AppendLine($"                      uint bh2 = (key * 0x{PatternPlan.BloomHashMul2:x8}u) >> 22;");
                    sb.AppendLine("                      candidateOk = ((LoadBloomBit(bh1) & LoadBloomBit(bh2)) != 0u);");
                    sb.AppendLine("                  }");
                    sb.AppendLine("                  [branch] if (candidateOk) {");
                    sb.AppendLine("                      [loop] for (uint r = broadEnd; r < ruleCount; r++) {");
                    sb.AppendLine("                          if ((h4 & rules[r].x) == rules[r].y) { narrowLowOk = true; break; }");
                    sb.AppendLine("                      }");
                    sb.AppendLine("                  }");
                    sb.AppendLine("              }");
                    sb.AppendLine("              [branch] if ((pureHighEnd > 0u) || broadLowOk || narrowLowOk) {");
                    sb.AppendLine($"                  uint c76 = ROTL(s{lane}.b, 30u);");
                    sb.AppendLine($"                  uint tw76 = {tw76Expr};");
                    sb.AppendLine($"                  uint a77 = (s{lane}.d + MIX3(s{lane}.a, c76, s{lane}.c) + ROTL(a76, 5u)) + ((blocks[76].{comp} ^ tw76) + phaseK.w);");
                    sb.AppendLine("                  uint h3 = ROTL(a77, 30u) + 0x10325476u;");
                    sb.AppendLine("                  [branch] if ((pureHighEnd > 0u) && (((filterFlags & 8u) == 0u) || (((pureHighNibMask >> (h3 >> 28)) & 1u) != 0u))) {");
                    sb.AppendLine("                      [loop] for (uint r = 0u; r < pureHighEnd; r++) {");
                    sb.AppendLine("                          uint4 rule = rules[r];");
                    sb.AppendLine("                          if ((h3 & rule.z) == rule.w) { matched = true; break; }");
                    sb.AppendLine("                      }");
                    sb.AppendLine("                  }");
                    sb.AppendLine("                  [branch] if (!matched && broadLowOk) {");
                    sb.AppendLine("                      [loop] for (uint r = pureHighEnd; r < broadEnd; r++) {");
                    sb.AppendLine("                          uint4 rule = rules[r];");
                    sb.AppendLine("                          if (((h4 & rule.x) == rule.y) && ((h3 & rule.z) == rule.w)) { matched = true; break; }");
                    sb.AppendLine("                      }");
                    sb.AppendLine("                  }");
                    sb.AppendLine("                  [branch] if (!matched && narrowLowOk) {");
                    sb.AppendLine("                      [loop] for (uint r = broadEnd; r < ruleCount; r++) {");
                    sb.AppendLine("                          uint4 rule = rules[r];");
                    sb.AppendLine("                          if (((h4 & rule.x) == rule.y) && ((h3 & rule.z) == rule.w)) { matched = true; break; }");
                    sb.AppendLine("                      }");
                    sb.AppendLine("                  }");
                    sb.AppendLine("              }");
                    sb.AppendLine("          }");
                    sb.AppendLine("          [branch] if (matched) {");
                    sb.AppendLine($"              uint slot = {lane}u * (capacity + 1u);");
                    sb.AppendLine("              uint idx;");
                    sb.AppendLine("              if (resultMode != 0u) {");
                    sb.AppendLine("                  InterlockedCompareExchange(matches[slot], 0u, 1u, idx);");
                    sb.AppendLine("              } else {");
                    sb.AppendLine("                  InterlockedAdd(matches[slot], 1u, idx);");
                    sb.AppendLine("              }");
                    sb.AppendLine("              if (idx < capacity) {");
                    sb.AppendLine("                  matches[slot + 1u + idx] = timestamp;");
                    sb.AppendLine("              }");
                    sb.AppendLine("          } }");
                }
                continue;
            }

            for (int lane = 0; lane < 4; lane++)
            {
                string baseExpr = t is 14 or 15
                    ? $"0x{templateFixed[t]:x8}u"
                    : $"blocks[{t}].{LaneComponents[lane]}";

                string wordExpr = mask == 0u
                    ? baseExpr
                    : $"(({baseExpr} ^ {MaskVarName(mask)}) + phaseK.{kComp})";

                sb.AppendLine($"        STEP(s{lane}, {wordExpr}, {mix});");
            }
        }

        sb.AppendLine("    }");
        sb.AppendLine("}");
        return sb.ToString();
    }

    private static string MaskVarName(uint mask) =>
        mask == 1u
            ? "timestamp"
            : BitOperations.IsPow2(mask)
                ? $"r{BitOperations.TrailingZeroCount(mask)}"
                : $"tw_{mask:x8}";
}
