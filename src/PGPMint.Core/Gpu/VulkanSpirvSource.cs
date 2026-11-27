using System.Numerics;
using System.Text;
using PGPMint.Core.Crypto;
using PGPMint.Core.Search;

namespace PGPMint.Core.Gpu;

public static class VulkanSpirvSource
{
    public const string KernelVersion = "vulkan-sha1-four-v6";
    public const int DefaultWorkgroupSize = 128;

    private const uint SpirvMagic = 0x07230203u;
    private const uint SpirvVersion13 = 0x00010300u;

    // SPIR-V 1.3 opcodes
    private const uint OpMemoryModel = 14;
    private const uint OpEntryPoint = 15;
    private const uint OpExecutionMode = 16;
    private const uint OpCapability = 17;
    private const uint OpTypeVoid = 19;
    private const uint OpTypeBool = 20;
    private const uint OpTypeInt = 21;
    private const uint OpTypeVector = 23;
    private const uint OpTypeArray = 28;
    private const uint OpTypeRuntimeArray = 29;
    private const uint OpTypeStruct = 30;
    private const uint OpTypePointer = 32;
    private const uint OpTypeFunction = 33;
    private const uint OpConstantTrue = 41;
    private const uint OpConstantFalse = 42;
    private const uint OpConstant = 43;
    private const uint OpFunction = 54;
    private const uint OpFunctionEnd = 56;
    private const uint OpVariable = 59;
    private const uint OpLoad = 61;
    private const uint OpStore = 62;
    private const uint OpAccessChain = 65;
    private const uint OpDecorate = 71;
    private const uint OpMemberDecorate = 72;
    private const uint OpCompositeExtract = 81;
    private const uint OpIAdd = 128;
    private const uint OpIMul = 132;
    private const uint OpLogicalOr = 166;
    private const uint OpLogicalAnd = 167;
    private const uint OpLogicalNot = 168;
    private const uint OpSelect = 169;
    private const uint OpIEqual = 170;
    private const uint OpINotEqual = 171;
    private const uint OpULessThan = 176;
    private const uint OpShiftRightLogical = 194;
    private const uint OpShiftLeftLogical = 196;
    private const uint OpBitwiseOr = 197;
    private const uint OpBitwiseXor = 198;
    private const uint OpBitwiseAnd = 199;
    private const uint OpAtomicCompareExchange = 230;
    private const uint OpAtomicIAdd = 234;
    private const uint OpLoopMerge = 246;
    private const uint OpSelectionMerge = 247;
    private const uint OpLabel = 248;
    private const uint OpBranch = 249;
    private const uint OpBranchConditional = 250;
    private const uint OpReturn = 253;

    // SPIR-V storage classes, decorations, and execution modes
    private const uint StorageClassInput = 1;
    private const uint StorageClassUniform = 2;
    private const uint StorageClassFunction = 7;
    private const uint StorageClassPushConstant = 9;
    private const uint StorageClassStorageBuffer = 12;

    private const uint DecorationBlock = 2;
    private const uint DecorationArrayStride = 6;
    private const uint DecorationBuiltIn = 11;
    private const uint DecorationBinding = 33;
    private const uint DecorationDescriptorSet = 34;
    private const uint DecorationOffset = 35;

    private const uint BuiltInGlobalInvocationId = 28;
    private const uint ExecutionModeLocalSize = 17;
    private const uint ExecutionModelGlCompute = 5;
    private const uint CapabilityShader = 1;
    private const uint LoopControlDontUnroll = 2u;

    public static byte[] BuildFourKeySpirv(int workgroupSize = DefaultWorkgroupSize)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(workgroupSize);

        uint[] templateFixed = Sha1ScheduleHelper.TemplateFixedSchedule;
        uint[] masks = Sha1ScheduleHelper.TimestampMasks;
        uint[] constants = Sha1ScheduleHelper.PhaseConstants;
        TimestampXorPlan xorPlan = Sha1ScheduleHelper.SharedXorPlan;

        var b = new Builder();
        uint tVoid = b.NewId(); b.EmitType(OpTypeVoid, tVoid);
        uint tFn = b.NewId(); b.EmitType(OpTypeFunction, tFn, tVoid);
        uint tBool = b.NewId(); b.EmitType(OpTypeBool, tBool);
        uint tU32 = b.NewId(); b.EmitType(OpTypeInt, tU32, 32, 0);
        uint tUVec3 = b.NewId(); b.EmitType(OpTypeVector, tUVec3, tU32, 3);
        uint tUVec4 = b.NewId(); b.EmitType(OpTypeVector, tUVec4, tU32, 4);

        uint cTrue = b.NewId(); b.EmitType(OpConstantTrue, tBool, cTrue);
        uint cFalse = b.NewId(); b.EmitType(OpConstantFalse, tBool, cFalse);

        uint Cu(uint value) => b.ConstU32(tU32, value);

        // Pre-register constants up front so type section stays well-formed.
        Cu(0u);
        Cu(1u);
        Cu(2u);
        Cu(3u);
        Cu(4u);
        Cu(5u);
        Cu(8u);
        Cu(22u);
        Cu(30u);
        Cu(31u);
        Cu(32u);
        Cu(64u);
        Cu(77u);
        Cu(0xFFFFFFFFu);
        Cu(PatternPlan.BloomHashMul1);
        Cu(PatternPlan.BloomHashMul2);
        Cu(unchecked(0u - constants[3]));
        Cu(unchecked(0u - 0xC3D2E1F0u));
        Cu(0x67452301u);
        Cu(0xEFCDAB89u);
        Cu(0x98BADCFEu);
        Cu(0x10325476u);
        Cu(0xC3D2E1F0u);
        for (int i = 0; i < constants.Length; i++) Cu(constants[i]);
        for (int i = 0; i < templateFixed.Length; i++) Cu(templateFixed[i]);
        for (uint i = 0; i < 80u; i++) Cu(i);

        uint c0 = Cu(0u);
        uint c1 = Cu(1u);
        uint c2 = Cu(2u);
        uint c3 = Cu(3u);
        uint c4 = Cu(4u);
        uint cShift5 = Cu(5u);
        uint c8 = Cu(8u);
        uint c22 = Cu(22u);
        uint c31 = Cu(31u);
        uint c64 = Cu(64u);
        uint c77 = Cu(77u);
        uint cAllOnes = Cu(0xFFFFFFFFu);
        uint cNegK3 = Cu(unchecked(0u - constants[3]));

        // Input: GlobalInvocationId
        uint tPtrInUVec3 = b.NewId(); b.EmitType(OpTypePointer, tPtrInUVec3, StorageClassInput, tUVec3);
        uint tPtrInU32 = b.NewId(); b.EmitType(OpTypePointer, tPtrInU32, StorageClassInput, tU32);
        uint vGid = b.NewId(); b.EmitGlobal(OpVariable, tPtrInUVec3, vGid, StorageClassInput);
        b.EmitDecoration(OpDecorate, vGid, DecorationBuiltIn, BuiltInGlobalInvocationId);

        // PushConstant block: 9 explicit uint32 scalars
        uint tPcStruct = b.NewId();
        b.EmitType(OpTypeStruct, tPcStruct, tU32, tU32, tU32, tU32, tU32, tU32, tU32, tU32, tU32);
        b.EmitDecoration(OpDecorate, tPcStruct, DecorationBlock);
        for (uint m = 0; m < 9; m++)
        {
            b.EmitDecoration(OpMemberDecorate, tPcStruct, m, DecorationOffset, m * 4u);
        }
        uint tPtrPcStruct = b.NewId(); b.EmitType(OpTypePointer, tPtrPcStruct, StorageClassPushConstant, tPcStruct);
        uint tPtrPcU32 = b.NewId(); b.EmitType(OpTypePointer, tPtrPcU32, StorageClassPushConstant, tU32);
        uint vPc = b.NewId(); b.EmitGlobal(OpVariable, tPtrPcStruct, vPc, StorageClassPushConstant);

        // UBO (set 0, binding 0): std140 struct { uvec4 w[77]; uvec4 k; uvec4 ruleHeader; uvec4 bloom[8]; uvec4 rules[64]; }
        uint tArr77 = b.NewId(); b.EmitType(OpTypeArray, tArr77, tUVec4, c77);
        b.EmitDecoration(OpDecorate, tArr77, DecorationArrayStride, 16u);
        uint tArr8 = b.NewId(); b.EmitType(OpTypeArray, tArr8, tUVec4, c8);
        b.EmitDecoration(OpDecorate, tArr8, DecorationArrayStride, 16u);
        uint tArr64 = b.NewId(); b.EmitType(OpTypeArray, tArr64, tUVec4, c64);
        b.EmitDecoration(OpDecorate, tArr64, DecorationArrayStride, 16u);

        uint tUboStruct = b.NewId(); b.EmitType(OpTypeStruct, tUboStruct, tArr77, tUVec4, tUVec4, tArr8, tArr64);
        b.EmitDecoration(OpDecorate, tUboStruct, DecorationBlock);
        b.EmitDecoration(OpMemberDecorate, tUboStruct, 0u, DecorationOffset, 0u);
        b.EmitDecoration(OpMemberDecorate, tUboStruct, 1u, DecorationOffset, 77u * 16u);
        b.EmitDecoration(OpMemberDecorate, tUboStruct, 2u, DecorationOffset, 78u * 16u);
        b.EmitDecoration(OpMemberDecorate, tUboStruct, 3u, DecorationOffset, 79u * 16u);
        b.EmitDecoration(OpMemberDecorate, tUboStruct, 4u, DecorationOffset, 87u * 16u);
        uint tPtrUboStruct = b.NewId(); b.EmitType(OpTypePointer, tPtrUboStruct, StorageClassUniform, tUboStruct);
        uint tPtrUboUVec4 = b.NewId(); b.EmitType(OpTypePointer, tPtrUboUVec4, StorageClassUniform, tUVec4);
        uint vUbo = b.NewId(); b.EmitGlobal(OpVariable, tPtrUboStruct, vUbo, StorageClassUniform);
        b.EmitDecoration(OpDecorate, vUbo, DecorationDescriptorSet, 0u);
        b.EmitDecoration(OpDecorate, vUbo, DecorationBinding, 0u);

        // SSBO (set 0, binding 1): SPIR-V 1.3 StorageBuffer Block struct { uint data[]; }
        uint tRtArr = b.NewId(); b.EmitType(OpTypeRuntimeArray, tRtArr, tU32);
        b.EmitDecoration(OpDecorate, tRtArr, DecorationArrayStride, 4u);
        uint tSsboStruct = b.NewId(); b.EmitType(OpTypeStruct, tSsboStruct, tRtArr);
        b.EmitDecoration(OpDecorate, tSsboStruct, DecorationBlock);
        b.EmitDecoration(OpMemberDecorate, tSsboStruct, 0u, DecorationOffset, 0u);
        uint tPtrSsboStruct = b.NewId(); b.EmitType(OpTypePointer, tPtrSsboStruct, StorageClassStorageBuffer, tSsboStruct);
        uint tPtrSsboU32 = b.NewId(); b.EmitType(OpTypePointer, tPtrSsboU32, StorageClassStorageBuffer, tU32);
        uint vSsbo = b.NewId(); b.EmitGlobal(OpVariable, tPtrSsboStruct, vSsbo, StorageClassStorageBuffer);
        b.EmitDecoration(OpDecorate, vSsbo, DecorationDescriptorSet, 0u);
        b.EmitDecoration(OpDecorate, vSsbo, DecorationBinding, 1u);

        uint tPtrFnU32 = b.NewId(); b.EmitType(OpTypePointer, tPtrFnU32, StorageClassFunction, tU32);
        uint tPtrFnBool = b.NewId(); b.EmitType(OpTypePointer, tPtrFnBool, StorageClassFunction, tBool);

        uint BinOp(uint op, uint ty, uint x, uint y)
        {
            uint r = b.NewId();
            b.EmitFunc(op, ty, r, x, y);
            return r;
        }
        uint IAdd(uint x, uint y) => BinOp(OpIAdd, tU32, x, y);
        uint IMul(uint x, uint y) => BinOp(OpIMul, tU32, x, y);
        uint BOr(uint x, uint y) => BinOp(OpBitwiseOr, tU32, x, y);
        uint BXor(uint x, uint y) => BinOp(OpBitwiseXor, tU32, x, y);
        uint BAnd(uint x, uint y) => BinOp(OpBitwiseAnd, tU32, x, y);
        uint Shr(uint x, uint y) => BinOp(OpShiftRightLogical, tU32, x, y);
        uint Rotl(uint x, int shift) => shift == 0
            ? x
            : BOr(BinOp(OpShiftLeftLogical, tU32, x, Cu((uint)shift)),
                  BinOp(OpShiftRightLogical, tU32, x, Cu((uint)(32 - shift))));

        uint MixOp(int phase, uint rb, uint rc, uint rd) => phase switch
        {
            0 => BXor(rd, BAnd(rb, BXor(rc, rd))),
            2 => BXor(rb, BAnd(BXor(rb, rc), BXor(rb, rd))),
            _ => BXor(BXor(rb, rc), rd)
        };

        uint Extract(uint vec, uint comp)
        {
            uint ce = b.NewId();
            b.EmitFunc(OpCompositeExtract, tU32, ce, vec, comp);
            return ce;
        }

        uint LoadBloomBit(uint bh)
        {
            uint wordIdx = Shr(bh, cShift5);
            uint vecIdx = Shr(wordIdx, c2);
            uint compIdx = BAnd(wordIdx, c3);
            uint pVec = b.NewId(); b.EmitFunc(OpAccessChain, tPtrUboUVec4, pVec, vUbo, c3, vecIdx);
            uint bVec = b.NewId(); b.EmitFunc(OpLoad, tUVec4, bVec, pVec);
            uint e0 = Extract(bVec, 0u);
            uint e1 = Extract(bVec, 1u);
            uint e2 = Extract(bVec, 2u);
            uint e3 = Extract(bVec, 3u);
            uint is0 = BinOp(OpIEqual, tBool, compIdx, c0);
            uint is2 = BinOp(OpIEqual, tBool, compIdx, c2);
            uint lt2 = BinOp(OpULessThan, tBool, compIdx, c2);
            uint s01 = b.NewId(); b.EmitFunc(OpSelect, tU32, s01, is0, e0, e1);
            uint s23 = b.NewId(); b.EmitFunc(OpSelect, tU32, s23, is2, e2, e3);
            uint word = b.NewId(); b.EmitFunc(OpSelect, tU32, word, lt2, s01, s23);
            return BAnd(Shr(word, BAnd(bh, c31)), c1);
        }

        uint fnMain = b.NewId();
        uint lblEntry = b.NewId();
        uint lblHdr = b.NewId();
        uint lblBody = b.NewId();
        uint lblCont = b.NewId();
        uint lblExit = b.NewId();

        b.EmitFunc(OpFunction, tVoid, fnMain, 0u, tFn);
        b.EmitFunc(OpLabel, lblEntry);

        uint vOff = b.NewId(); b.EmitFunc(OpVariable, tPtrFnU32, vOff, StorageClassFunction);
        uint vIdx = b.NewId(); b.EmitFunc(OpVariable, tPtrFnU32, vIdx, StorageClassFunction);
        uint vRuleIdx = b.NewId(); b.EmitFunc(OpVariable, tPtrFnU32, vRuleIdx, StorageClassFunction);
        uint vMatched = b.NewId(); b.EmitFunc(OpVariable, tPtrFnBool, vMatched, StorageClassFunction);
        uint vCandOk = b.NewId(); b.EmitFunc(OpVariable, tPtrFnBool, vCandOk, StorageClassFunction);
        uint vNeedHigh = b.NewId(); b.EmitFunc(OpVariable, tPtrFnBool, vNeedHigh, StorageClassFunction);

        uint pGidX = b.NewId(); b.EmitFunc(OpAccessChain, tPtrInU32, pGidX, vGid, c0);
        uint gidX = b.NewId(); b.EmitFunc(OpLoad, tU32, gidX, pGidX);
        b.EmitFunc(OpStore, vOff, gidX);

        uint[] pc = new uint[9];
        for (uint i = 0; i < 9u; i++)
        {
            uint pp = b.NewId(); b.EmitFunc(OpAccessChain, tPtrPcU32, pp, vPc, Cu(i));
            uint pv = b.NewId(); b.EmitFunc(OpLoad, tU32, pv, pp);
            pc[i] = pv;
        }

        uint pFirst = pc[0], pCount = pc[1], pMaskLow = pc[2], pTargetLow = pc[3];
        uint pMaskHigh = pc[4], pTargetHigh = pc[5], pCap = pc[6], pStride = pc[7], pMode = pc[8];
        uint tLowNoK3 = IAdd(Rotl(IAdd(pTargetLow, Cu(unchecked(0u - 0xC3D2E1F0u))), 2), cNegK3);

        uint pKVec = b.NewId(); b.EmitFunc(OpAccessChain, tPtrUboUVec4, pKVec, vUbo, c1);
        uint kVec = b.NewId(); b.EmitFunc(OpLoad, tUVec4, kVec, pKVec);
        uint[] ks = new uint[4];
        for (uint comp = 0; comp < 4u; comp++)
        {
            ks[comp] = Extract(kVec, comp);
        }

        uint pRuleHdr = b.NewId(); b.EmitFunc(OpAccessChain, tPtrUboUVec4, pRuleHdr, vUbo, c2);
        uint ruleHdrVec = b.NewId(); b.EmitFunc(OpLoad, tUVec4, ruleHdrVec, pRuleHdr);
        uint ruleCount = Extract(ruleHdrVec, 0u);
        uint commonLowMask = Extract(ruleHdrVec, 1u);
        uint filterFlags = Extract(ruleHdrVec, 2u);
        uint isSingleRule = BinOp(OpIEqual, tBool, ruleCount, c1);
        uint hasZeroLowBool = BinOp(OpINotEqual, tBool, BAnd(filterFlags, c1), c0);
        uint notHasZeroLowBool = b.NewId(); b.EmitFunc(OpLogicalNot, tBool, notHasZeroLowBool, hasZeroLowBool);
        uint useBloomBool = BinOp(OpINotEqual, tBool, BAnd(filterFlags, c2), c0);

        uint[] LoadSchedule(int round)
        {
            uint pw = b.NewId(); b.EmitFunc(OpAccessChain, tPtrUboUVec4, pw, vUbo, c0, Cu((uint)round));
            uint wv = b.NewId(); b.EmitFunc(OpLoad, tUVec4, wv, pw);
            return [Extract(wv, 0u), Extract(wv, 1u), Extract(wv, 2u), Extract(wv, 3u)];
        }

        b.EmitFunc(OpBranch, lblHdr);
        b.EmitFunc(OpLabel, lblHdr);
        uint curOff = b.NewId(); b.EmitFunc(OpLoad, tU32, curOff, vOff);
        uint cond = BinOp(OpULessThan, tBool, curOff, pCount);
        b.EmitFunc(OpLoopMerge, lblExit, lblCont, LoopControlDontUnroll);
        b.EmitFunc(OpBranchConditional, cond, lblBody, lblExit);

        b.EmitFunc(OpLabel, lblBody);
        uint ts = IAdd(pFirst, curOff);

        var twMap = new Dictionary<uint, uint> { [1u] = ts };
        var xorSteps = xorPlan.Steps.ToDictionary(step => step.ResultMask);
        uint GetTimestampWord(uint mask)
        {
            if (twMap.TryGetValue(mask, out uint existing))
            {
                return existing;
            }

            uint computed;
            if (BitOperations.IsPow2(mask))
            {
                computed = Rotl(ts, BitOperations.TrailingZeroCount(mask));
            }
            else
            {
                TimestampXorStep step = xorSteps[mask];
                computed = BXor(GetTimestampWord(step.LeftMask), GetTimestampWord(step.RightMask));
            }

            twMap[mask] = computed;
            return computed;
        }

        uint shA = Cu(0x67452301u);
        uint shB = Cu(0xEFCDAB89u);
        uint shC = Cu(0x98BADCFEu);
        uint shD = Cu(0x10325476u);
        uint shE = Cu(0xC3D2E1F0u);

        for (int t = 0; t < 5; t++)
        {
            uint w = t == 1 ? IAdd(ts, ks[0]) : Cu(templateFixed[t]);
            uint nx = IAdd(IAdd(shE, MixOp(t / 20, shB, shC, shD)), IAdd(Rotl(shA, 5), w));
            shE = shD;
            shD = shC;
            shC = Rotl(shB, 30);
            shB = shA;
            shA = nx;
        }

        uint[] la = { shA, shA, shA, shA };
        uint[] lb = { shB, shB, shB, shB };
        uint[] lc = { shC, shC, shC, shC };
        uint[] ld = { shD, shD, shD, shD };
        uint[] le = { shE, shE, shE, shE };

        // Round 5 shared base5 & c5
        uint[] schedule5 = LoadSchedule(5);
        uint base5 = IAdd(IAdd(shE, MixOp(0, shB, shC, shD)), Rotl(shA, 5));
        uint c5 = Rotl(shB, 30);
        for (int lane = 0; lane < 4; lane++)
        {
            le[lane] = shD;
            ld[lane] = shC;
            lc[lane] = c5;
            lb[lane] = shA;
            la[lane] = IAdd(base5, schedule5[lane]);
        }

        // Round 6 shared base6 & c6
        uint[] schedule6 = LoadSchedule(6);
        uint base6 = IAdd(le[0], MixOp(0, lb[0], lc[0], ld[0]));
        uint c6 = Rotl(lb[0], 30);
        for (int lane = 0; lane < 4; lane++)
        {
            uint nx = IAdd(IAdd(base6, Rotl(la[lane], 5)), schedule6[lane]);
            le[lane] = ld[lane];
            ld[lane] = lc[lane];
            lc[lane] = c6;
            lb[lane] = la[lane];
            la[lane] = nx;
        }

        for (int t = 7; t < Sha1ScheduleHelper.ScheduleRounds - 1; t++)
        {
            uint mask = masks[t];
            int phase = t / 20;
            uint kv = ks[phase];
            uint[] schedule = t is 14 or 15 ? [] : LoadSchedule(t);
            uint tw = mask == 0u ? c0 : GetTimestampWord(mask);

            if (t == 75)
            {
                // Materialize rotations needed by round 76 in lblBody so they dominate every lane's branch blocks.
                uint mask76Remaining = masks[76];
                var mask76Shifts = new List<uint>(4);
                while (mask76Remaining != 0u)
                {
                    uint bit = mask76Remaining & (~mask76Remaining + 1u);
                    mask76Remaining ^= bit;
                    mask76Shifts.Add(GetTimestampWord(bit));
                }

                uint ComputeH3ForLane(int laneIdx, uint a76FullVal)
                {
                    uint c76 = Rotl(lb[laneIdx], 30);
                    uint w76Lane = LoadSchedule(76)[laneIdx];
                    uint tw76 = mask76Shifts[0];
                    for (int sIdx = 1; sIdx < mask76Shifts.Count; sIdx++)
                    {
                        tw76 = BXor(tw76, mask76Shifts[sIdx]);
                    }
                    uint a77 = IAdd(
                        IAdd(IAdd(ld[laneIdx], MixOp(3, la[laneIdx], c76, lc[laneIdx])), Rotl(a76FullVal, 5)),
                        IAdd(BXor(w76Lane, tw76), kv));
                    return IAdd(Rotl(a77, 30), Cu(0x10325476u));
                }

                for (int lane = 0; lane < 4; lane++)
                {
                    uint t1 = IAdd(IAdd(le[lane], MixOp(phase, lb[lane], lc[lane], ld[lane])), Rotl(la[lane], 5));
                    uint a76Nk = IAdd(t1, BXor(schedule[lane], tw));

                    b.EmitFunc(OpStore, vMatched, cFalse);

                    uint lSingle = b.NewId();
                    uint lMulti = b.NewId();
                    uint lAfterMatch = b.NewId();
                    b.EmitFunc(OpSelectionMerge, lAfterMatch, 0u);
                    b.EmitFunc(OpBranchConditional, isSingleRule, lSingle, lMulti);

                    // --- Single-rule 0%-overhead fast path ---
                    b.EmitFunc(OpLabel, lSingle);
                    uint isFullLow = BinOp(OpIEqual, tBool, pMaskLow, cAllOnes);
                    uint eqFast = BinOp(OpIEqual, tBool, a76Nk, tLowNoK3);
                    uint a76Single = IAdd(a76Nk, kv);
                    uint h4Single = IAdd(Rotl(a76Single, 30), Cu(0xC3D2E1F0u));
                    uint eqMasked = BinOp(OpIEqual, tBool, BAnd(h4Single, pMaskLow), pTargetLow);
                    uint lowOk = b.NewId();
                    b.EmitFunc(OpSelect, tBool, lowOk, isFullLow, eqFast, eqMasked);

                    uint lSingleHitChk = b.NewId();
                    uint lEndSingle = b.NewId();
                    b.EmitFunc(OpSelectionMerge, lEndSingle, 0u);
                    b.EmitFunc(OpBranchConditional, lowOk, lSingleHitChk, lEndSingle);

                    b.EmitFunc(OpLabel, lSingleHitChk);
                    uint isZeroHigh = BinOp(OpIEqual, tBool, pMaskHigh, c0);
                    uint h3Single = ComputeH3ForLane(lane, a76Single);
                    uint highEq = BinOp(OpIEqual, tBool, BAnd(h3Single, pMaskHigh), pTargetHigh);
                    uint allOk = BinOp(OpLogicalOr, tBool, isZeroHigh, highEq);
                    b.EmitFunc(OpStore, vMatched, allOk);
                    b.EmitFunc(OpBranch, lEndSingle);

                    b.EmitFunc(OpLabel, lEndSingle);
                    b.EmitFunc(OpBranch, lAfterMatch);

                    // --- Multi-rule path (2..64 rules + 1024-bit Bloom pre-filter) ---
                    b.EmitFunc(OpLabel, lMulti);
                    uint a76Multi = IAdd(a76Nk, kv);
                    uint h4Multi = IAdd(Rotl(a76Multi, 30), Cu(0xC3D2E1F0u));
                    b.EmitFunc(OpStore, vCandOk, cTrue);

                    uint lBloomChk = b.NewId();
                    uint lAfterBloom = b.NewId();
                    b.EmitFunc(OpSelectionMerge, lAfterBloom, 0u);
                    b.EmitFunc(OpBranchConditional, useBloomBool, lBloomChk, lAfterBloom);

                    b.EmitFunc(OpLabel, lBloomChk);
                    uint bKey = BAnd(h4Multi, commonLowMask);
                    uint bh1 = Shr(IMul(bKey, Cu(PatternPlan.BloomHashMul1)), c22);
                    uint bh2 = Shr(IMul(bKey, Cu(PatternPlan.BloomHashMul2)), c22);
                    uint bit1 = LoadBloomBit(bh1);
                    uint bit2 = LoadBloomBit(bh2);
                    uint bloomPass = BinOp(OpINotEqual, tBool, BAnd(bit1, bit2), c0);
                    b.EmitFunc(OpStore, vCandOk, bloomPass);
                    b.EmitFunc(OpBranch, lAfterBloom);

                    b.EmitFunc(OpLabel, lAfterBloom);
                    uint candOkVal = b.NewId(); b.EmitFunc(OpLoad, tBool, candOkVal, vCandOk);
                    uint lMultiScan = b.NewId();
                    uint lEndMulti = b.NewId();
                    b.EmitFunc(OpSelectionMerge, lEndMulti, 0u);
                    b.EmitFunc(OpBranchConditional, candOkVal, lMultiScan, lEndMulti);

                    b.EmitFunc(OpLabel, lMultiScan);
                    b.EmitFunc(OpStore, vNeedHigh, hasZeroLowBool);

                    uint lInitLowLoop = b.NewId();
                    uint lAfterLowLoop = b.NewId();
                    b.EmitFunc(OpSelectionMerge, lAfterLowLoop, 0u);
                    b.EmitFunc(OpBranchConditional, notHasZeroLowBool, lInitLowLoop, lAfterLowLoop);

                    b.EmitFunc(OpLabel, lInitLowLoop);
                    b.EmitFunc(OpStore, vRuleIdx, c0);
                    uint lLowLoopHdr = b.NewId();
                    uint lLowLoopBody = b.NewId();
                    uint lLowLoopHit = b.NewId();
                    uint lLowLoopCont = b.NewId();
                    uint lLowLoopExit = b.NewId();
                    b.EmitFunc(OpBranch, lLowLoopHdr);

                    b.EmitFunc(OpLabel, lLowLoopHdr);
                    uint rLow = b.NewId(); b.EmitFunc(OpLoad, tU32, rLow, vRuleIdx);
                    uint rLowCond = BinOp(OpULessThan, tBool, rLow, ruleCount);
                    b.EmitFunc(OpLoopMerge, lLowLoopExit, lLowLoopCont, 0u);
                    b.EmitFunc(OpBranchConditional, rLowCond, lLowLoopBody, lLowLoopExit);

                    b.EmitFunc(OpLabel, lLowLoopBody);
                    uint pRuleLow = b.NewId(); b.EmitFunc(OpAccessChain, tPtrUboUVec4, pRuleLow, vUbo, c4, rLow);
                    uint ruleLowVec = b.NewId(); b.EmitFunc(OpLoad, tUVec4, ruleLowVec, pRuleLow);
                    uint rml = Extract(ruleLowVec, 0u);
                    uint rtl = Extract(ruleLowVec, 1u);
                    uint lowRuleEq = BinOp(OpIEqual, tBool, BAnd(h4Multi, rml), rtl);
                    b.EmitFunc(OpBranchConditional, lowRuleEq, lLowLoopHit, lLowLoopCont);

                    b.EmitFunc(OpLabel, lLowLoopHit);
                    b.EmitFunc(OpStore, vNeedHigh, cTrue);
                    b.EmitFunc(OpBranch, lLowLoopExit);

                    b.EmitFunc(OpLabel, lLowLoopCont);
                    b.EmitFunc(OpStore, vRuleIdx, IAdd(rLow, c1));
                    b.EmitFunc(OpBranch, lLowLoopHdr);

                    b.EmitFunc(OpLabel, lLowLoopExit);
                    b.EmitFunc(OpBranch, lAfterLowLoop);

                    b.EmitFunc(OpLabel, lAfterLowLoop);
                    uint needHighVal = b.NewId(); b.EmitFunc(OpLoad, tBool, needHighVal, vNeedHigh);
                    uint lHighCheck = b.NewId();
                    uint lEndMultiScan = b.NewId();
                    b.EmitFunc(OpSelectionMerge, lEndMultiScan, 0u);
                    b.EmitFunc(OpBranchConditional, needHighVal, lHighCheck, lEndMultiScan);

                    b.EmitFunc(OpLabel, lHighCheck);
                    uint h3Multi = ComputeH3ForLane(lane, a76Multi);
                    b.EmitFunc(OpStore, vRuleIdx, c0);
                    uint lHighLoopHdr = b.NewId();
                    uint lHighLoopBody = b.NewId();
                    uint lHighLoopHit = b.NewId();
                    uint lHighLoopCont = b.NewId();
                    uint lHighLoopExit = b.NewId();
                    b.EmitFunc(OpBranch, lHighLoopHdr);

                    b.EmitFunc(OpLabel, lHighLoopHdr);
                    uint rHigh = b.NewId(); b.EmitFunc(OpLoad, tU32, rHigh, vRuleIdx);
                    uint rHighCond = BinOp(OpULessThan, tBool, rHigh, ruleCount);
                    b.EmitFunc(OpLoopMerge, lHighLoopExit, lHighLoopCont, 0u);
                    b.EmitFunc(OpBranchConditional, rHighCond, lHighLoopBody, lHighLoopExit);

                    b.EmitFunc(OpLabel, lHighLoopBody);
                    uint pRuleFull = b.NewId(); b.EmitFunc(OpAccessChain, tPtrUboUVec4, pRuleFull, vUbo, c4, rHigh);
                    uint ruleFullVec = b.NewId(); b.EmitFunc(OpLoad, tUVec4, ruleFullVec, pRuleFull);
                    uint flMl = Extract(ruleFullVec, 0u);
                    uint flTl = Extract(ruleFullVec, 1u);
                    uint flMh = Extract(ruleFullVec, 2u);
                    uint flTh = Extract(ruleFullVec, 3u);
                    uint eqL = BinOp(OpIEqual, tBool, BAnd(h4Multi, flMl), flTl);
                    uint eqH = BinOp(OpIEqual, tBool, BAnd(h3Multi, flMh), flTh);
                    uint eqBoth = BinOp(OpLogicalAnd, tBool, eqL, eqH);
                    b.EmitFunc(OpBranchConditional, eqBoth, lHighLoopHit, lHighLoopCont);

                    b.EmitFunc(OpLabel, lHighLoopHit);
                    b.EmitFunc(OpStore, vMatched, cTrue);
                    b.EmitFunc(OpBranch, lHighLoopExit);

                    b.EmitFunc(OpLabel, lHighLoopCont);
                    b.EmitFunc(OpStore, vRuleIdx, IAdd(rHigh, c1));
                    b.EmitFunc(OpBranch, lHighLoopHdr);

                    b.EmitFunc(OpLabel, lHighLoopExit);
                    b.EmitFunc(OpBranch, lEndMultiScan);

                    b.EmitFunc(OpLabel, lEndMultiScan);
                    b.EmitFunc(OpBranch, lEndMulti);

                    b.EmitFunc(OpLabel, lEndMulti);
                    b.EmitFunc(OpBranch, lAfterMatch);

                    // --- Shared atomic hit storage ---
                    b.EmitFunc(OpLabel, lAfterMatch);
                    uint didMatch = b.NewId(); b.EmitFunc(OpLoad, tBool, didMatch, vMatched);
                    uint lStore = b.NewId();
                    uint lAfterLane = b.NewId();
                    b.EmitFunc(OpSelectionMerge, lAfterLane, 0u);
                    b.EmitFunc(OpBranchConditional, didMatch, lStore, lAfterLane);

                    b.EmitFunc(OpLabel, lStore);
                    uint slot = IMul(Cu((uint)lane), IAdd(pCap, c1));
                    uint pCntPtr = b.NewId(); b.EmitFunc(OpAccessChain, tPtrSsboU32, pCntPtr, vSsbo, c0, slot);
                    uint isFindOne = BinOp(OpINotEqual, tBool, pMode, c0);
                    uint lCas = b.NewId();
                    uint lAdd = b.NewId();
                    uint lGotIdx = b.NewId();
                    b.EmitFunc(OpSelectionMerge, lGotIdx, 0u);
                    b.EmitFunc(OpBranchConditional, isFindOne, lCas, lAdd);

                    b.EmitFunc(OpLabel, lCas);
                    uint idxCas = b.NewId();
                    b.EmitFunc(OpAtomicCompareExchange, tU32, idxCas, pCntPtr, c1, c0, c0, c1, c0);
                    b.EmitFunc(OpStore, vIdx, idxCas);
                    b.EmitFunc(OpBranch, lGotIdx);

                    b.EmitFunc(OpLabel, lAdd);
                    uint idxAdd = b.NewId();
                    b.EmitFunc(OpAtomicIAdd, tU32, idxAdd, pCntPtr, c1, c0, c1);
                    b.EmitFunc(OpStore, vIdx, idxAdd);
                    b.EmitFunc(OpBranch, lGotIdx);

                    b.EmitFunc(OpLabel, lGotIdx);
                    uint gotIdx = b.NewId(); b.EmitFunc(OpLoad, tU32, gotIdx, vIdx);
                    uint inCap = BinOp(OpULessThan, tBool, gotIdx, pCap);
                    uint lWriteTs = b.NewId();
                    uint lDoneStore = b.NewId();
                    b.EmitFunc(OpSelectionMerge, lDoneStore, 0u);
                    b.EmitFunc(OpBranchConditional, inCap, lWriteTs, lDoneStore);

                    b.EmitFunc(OpLabel, lWriteTs);
                    uint outPos = IAdd(slot, IAdd(c1, gotIdx));
                    uint pOutPtr = b.NewId(); b.EmitFunc(OpAccessChain, tPtrSsboU32, pOutPtr, vSsbo, c0, outPos);
                    b.EmitFunc(OpStore, pOutPtr, ts);
                    b.EmitFunc(OpBranch, lDoneStore);

                    b.EmitFunc(OpLabel, lDoneStore);
                    b.EmitFunc(OpBranch, lAfterLane);

                    b.EmitFunc(OpLabel, lAfterLane);
                }
                continue;
            }

            for (int lane = 0; lane < 4; lane++)
            {
                uint t1 = IAdd(IAdd(le[lane], MixOp(phase, lb[lane], lc[lane], ld[lane])), Rotl(la[lane], 5));
                uint bw = t is 14 or 15 ? Cu(templateFixed[t]) : schedule[lane];
                uint nx = mask == 0u
                    ? IAdd(t1, bw)
                    : IAdd(t1, IAdd(BXor(bw, tw), kv));

                le[lane] = ld[lane];
                ld[lane] = lc[lane];
                lc[lane] = Rotl(lb[lane], 30);
                lb[lane] = la[lane];
                la[lane] = nx;
            }
        }

        b.EmitFunc(OpBranch, lblCont);
        b.EmitFunc(OpLabel, lblCont);
        b.EmitFunc(OpStore, vOff, IAdd(curOff, pStride));
        b.EmitFunc(OpBranch, lblHdr);

        b.EmitFunc(OpLabel, lblExit);
        b.EmitFunc(OpReturn);
        b.EmitFunc(OpFunctionEnd);

        // SPIR-V 1.3: OpEntryPoint MUST list only Input/Output globals (vGid).
        return b.Assemble(fnMain, workgroupSize, vGid);
    }

    private sealed class Builder
    {
        private readonly List<uint> _decorations = new();
        private readonly List<uint> _typesConsts = new();
        private readonly List<uint> _globals = new();
        private readonly List<uint> _func = new();
        private readonly Dictionary<uint, uint> _constU32Map = new();
        private uint _nextId = 1;

        public uint NewId() => _nextId++;

        public uint ConstU32(uint typeU32, uint value)
        {
            if (!_constU32Map.TryGetValue(value, out uint id))
            {
                id = NewId();
                Emit(_typesConsts, OpConstant, typeU32, id, value);
                _constU32Map[value] = id;
            }
            return id;
        }

        public void EmitDecoration(uint opcode, params uint[] operands) => Emit(_decorations, opcode, operands);
        public void EmitType(uint opcode, params uint[] operands) => Emit(_typesConsts, opcode, operands);
        public void EmitGlobal(uint opcode, params uint[] operands) => Emit(_globals, opcode, operands);
        public void EmitFunc(uint opcode, params uint[] operands) => Emit(_func, opcode, operands);

        public byte[] Assemble(uint entryFnId, int workgroupSize, uint vGid)
        {
            var words = new List<uint>(28_000)
            {
                SpirvMagic,
                SpirvVersion13,
                0u,
                _nextId,
                0u
            };

            Emit(words, OpCapability, CapabilityShader);
            Emit(words, OpMemoryModel, 0u, 1u); // Logical, GLSL450

            byte[] entryBytes = Encoding.ASCII.GetBytes("main\0");
            int paddedWords = (entryBytes.Length + 3) / 4;
            var epWords = new uint[2 + paddedWords + 1];
            epWords[0] = ExecutionModelGlCompute;
            epWords[1] = entryFnId;
            for (int w = 0; w < paddedWords; w++)
            {
                uint word = 0u;
                for (int b = 0; b < 4; b++)
                {
                    int idx = w * 4 + b;
                    if (idx < entryBytes.Length)
                    {
                        word |= (uint)entryBytes[idx] << (8 * b);
                    }
                }
                epWords[2 + w] = word;
            }
            epWords[2 + paddedWords] = vGid;
            Emit(words, OpEntryPoint, epWords);

            Emit(words, OpExecutionMode, entryFnId, ExecutionModeLocalSize, (uint)workgroupSize, 1u, 1u);

            words.AddRange(_decorations);
            words.AddRange(_typesConsts);
            words.AddRange(_globals);
            words.AddRange(_func);

            var bytes = new byte[words.Count * sizeof(uint)];
            Buffer.BlockCopy(words.ToArray(), 0, bytes, 0, bytes.Length);
            return bytes;
        }

        private static void Emit(List<uint> dest, uint opcode, params uint[] operands)
        {
            dest.Add((((uint)operands.Length + 1u) << 16) | opcode);
            dest.AddRange(operands);
        }
    }
}
