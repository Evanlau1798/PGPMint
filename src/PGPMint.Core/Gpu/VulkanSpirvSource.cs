using System.Numerics;
using System.Text;
using PGPMint.Core.Crypto;
using PGPMint.Core.Search;

namespace PGPMint.Core.Gpu;

public static class VulkanSpirvSource
{
    public const string KernelVersion = "vulkan-sha1-four-v10";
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
    private const uint OpUGreaterThan = 173;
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

    public static byte[] BuildFourKeySpirv(int workgroupSize = DefaultWorkgroupSize, bool enableNvidiaImadOffload = false) =>
        BuildSpirvCore(workgroupSize, includeMultiRule: true, enableNvidiaImadOffload);

    internal static byte[] BuildFourKeySingleRuleSpirv(int workgroupSize = DefaultWorkgroupSize, bool enableNvidiaImadOffload = false) =>
        BuildSpirvCore(workgroupSize, includeMultiRule: false, enableNvidiaImadOffload);

    internal static byte[] BuildSpecializedMultiRuleSpirv(int workgroupSize, PatternPlan plan, bool enableNvidiaImadOffload = false)
    {
        if (plan.HasExtendedPredicates)
        {
            return BuildExtendedSpecializedSpirv(workgroupSize, plan, enableNvidiaImadOffload);
        }

        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(workgroupSize);

        uint[] templateFixed = Sha1ScheduleHelper.TemplateFixedSchedule;
        uint[] masks = Sha1ScheduleHelper.TimestampMasks;
        uint[] constants = Sha1ScheduleHelper.PhaseConstants;
        TimestampXorPlan xorPlan = Sha1ScheduleHelper.SharedXorPlan;

        KeyIdRule[] rules = plan.Rules;
        KeyIdRule[] pureHigh = rules.Where(static r => r.MaskLow == 0u).ToArray();
        KeyIdRule[] fullLow = rules.Where(static r => r.MaskLow == 0xFFFFFFFFu).ToArray();
        KeyIdRule[] partialLow = rules.Where(static r => r.MaskLow != 0u && r.MaskLow != 0xFFFFFFFFu).ToArray();

        bool needsH4 = partialLow.Length > 0;
        bool anyRuleNeedsH3 = rules.Any(static r => r.MaskHigh != 0u);
        bool pureNeedsCookedH3 = pureHigh.Any(static r => r.MaskHigh != 0u && r.MaskHigh != 0xFFFFFFFFu);

        static uint FoldNoK3(uint targetWord, uint iv) =>
            unchecked(BitOperations.RotateLeft(unchecked(targetWord - iv), 2) - 0xCA62C1D6u);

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

        // Pre-register all constants up front so SPIR-V type/constant section stays strictly ordered.
        for (uint i = 0; i <= 80u; i++) Cu(i);
        Cu(0xFFFFFFFFu);
        Cu(0x67452301u); Cu(0xEFCDAB89u); Cu(0x98BADCFEu); Cu(0x10325476u); Cu(0xC3D2E1F0u);
        foreach (uint k in constants) Cu(k);
        foreach (uint tf in templateFixed) Cu(tf);
        foreach (KeyIdRule r in rules)
        {
            Cu(r.MaskLow); Cu(r.TargetLow); Cu(r.MaskHigh); Cu(r.TargetHigh);
            if (r.MaskLow == 0xFFFFFFFFu) Cu(FoldNoK3(r.TargetLow, 0xC3D2E1F0u));
            if (r.MaskHigh == 0xFFFFFFFFu) Cu(FoldNoK3(r.TargetHigh, 0x10325476u));
        }

        uint c0 = Cu(0u), c1 = Cu(1u), c8 = Cu(8u), c64 = Cu(64u), c77 = Cu(77u);

        uint tPtrInUVec3 = b.NewId(); b.EmitType(OpTypePointer, tPtrInUVec3, StorageClassInput, tUVec3);
        uint tPtrInU32 = b.NewId(); b.EmitType(OpTypePointer, tPtrInU32, StorageClassInput, tU32);
        uint vGid = b.NewId(); b.EmitGlobal(OpVariable, tPtrInUVec3, vGid, StorageClassInput);
        b.EmitDecoration(OpDecorate, vGid, DecorationBuiltIn, BuiltInGlobalInvocationId);

        uint tPcStruct = b.NewId();
        b.EmitType(OpTypeStruct, tPcStruct, tU32, tU32, tU32, tU32, tU32, tU32, tU32, tU32, tU32);
        b.EmitDecoration(OpDecorate, tPcStruct, DecorationBlock);
        for (uint m = 0; m < 9; m++) b.EmitDecoration(OpMemberDecorate, tPcStruct, m, DecorationOffset, m * 4u);
        uint tPtrPcStruct = b.NewId(); b.EmitType(OpTypePointer, tPtrPcStruct, StorageClassPushConstant, tPcStruct);
        uint tPtrPcU32 = b.NewId(); b.EmitType(OpTypePointer, tPtrPcU32, StorageClassPushConstant, tU32);
        uint vPc = b.NewId(); b.EmitGlobal(OpVariable, tPtrPcStruct, vPc, StorageClassPushConstant);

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

        uint BinOp(uint op, uint ty, uint x, uint y) { uint r = b.NewId(); b.EmitFunc(op, ty, r, x, y); return r; }
        uint IAdd(uint x, uint y) => BinOp(OpIAdd, tU32, x, y);
        uint IMul(uint x, uint y) => BinOp(OpIMul, tU32, x, y);
        uint BOr(uint x, uint y) => BinOp(OpBitwiseOr, tU32, x, y);
        uint BXor(uint x, uint y) => BinOp(OpBitwiseXor, tU32, x, y);
        uint BAnd(uint x, uint y) => BinOp(OpBitwiseAnd, tU32, x, y);
        uint IEq(uint x, uint y) => BinOp(OpIEqual, tBool, x, y);
        uint LOr(uint x, uint y) => BinOp(OpLogicalOr, tBool, x, y);
        uint LAnd(uint x, uint y) => BinOp(OpLogicalAnd, tBool, x, y);
        uint Rotl(uint x, int shift) => shift == 0 ? x : BOr(BinOp(OpShiftLeftLogical, tU32, x, Cu((uint)shift)), BinOp(OpShiftRightLogical, tU32, x, Cu((uint)(32 - shift))));
        uint MixOp(int phase, uint rb, uint rc, uint rd) => phase switch
        {
            0 => BXor(rd, BAnd(rb, BXor(rc, rd))),
            2 => BXor(rb, BAnd(BXor(rb, rc), BXor(rb, rd))),
            _ => BXor(BXor(rb, rc), rd)
        };
        uint Extract(uint vec, uint comp) { uint ce = b.NewId(); b.EmitFunc(OpCompositeExtract, tU32, ce, vec, comp); return ce; }

        uint fnMain = b.NewId();
        uint lblEntry = b.NewId(), lblHdr = b.NewId(), lblBody = b.NewId(), lblCont = b.NewId(), lblExit = b.NewId();
        b.EmitFunc(OpFunction, tVoid, fnMain, 0u, tFn);
        b.EmitFunc(OpLabel, lblEntry);

        uint vOff = b.NewId(); b.EmitFunc(OpVariable, tPtrFnU32, vOff, StorageClassFunction);
        uint vIdx = b.NewId(); b.EmitFunc(OpVariable, tPtrFnU32, vIdx, StorageClassFunction);
        uint vMatched = b.NewId(); b.EmitFunc(OpVariable, tPtrFnBool, vMatched, StorageClassFunction);

        uint pGidX = b.NewId(); b.EmitFunc(OpAccessChain, tPtrInU32, pGidX, vGid, c0);
        uint gidX = b.NewId(); b.EmitFunc(OpLoad, tU32, gidX, pGidX);
        b.EmitFunc(OpStore, vOff, gidX);

        uint[] pc = new uint[9];
        foreach (uint i in new[] { 0u, 1u, 6u, 7u, 8u })
        {
            uint pp = b.NewId(); b.EmitFunc(OpAccessChain, tPtrPcU32, pp, vPc, Cu(i));
            uint pv = b.NewId(); b.EmitFunc(OpLoad, tU32, pv, pp);
            pc[i] = pv;
        }
        uint pFirst = pc[0], pCount = pc[1], pCap = pc[6], pStride = pc[7], pMode = pc[8];
        uint vOne = c1;
        if (enableNvidiaImadOffload)
        {
            uint isImpossible = IEq(pMode, Cu(0xFFFFFFFFu));
            vOne = b.NewId();
            b.EmitFunc(OpSelect, tU32, vOne, isImpossible, pFirst, c1);
        }

        var wVecs = new uint[Sha1ScheduleHelper.ScheduleRounds][];
        for (int t = 5; t < Sha1ScheduleHelper.ScheduleRounds; t++)
        {
            if (t is 14 or 15) continue;
            if (t == 76 && !anyRuleNeedsH3) continue;
            uint pw = b.NewId(); b.EmitFunc(OpAccessChain, tPtrUboUVec4, pw, vUbo, c0, Cu((uint)t));
            uint wv = b.NewId(); b.EmitFunc(OpLoad, tUVec4, wv, pw);
            wVecs[t] = [Extract(wv, 0u), Extract(wv, 1u), Extract(wv, 2u), Extract(wv, 3u)];
        }

        b.EmitFunc(OpBranch, lblHdr);
        b.EmitFunc(OpLabel, lblHdr);
        uint curOff = b.NewId(); b.EmitFunc(OpLoad, tU32, curOff, vOff);
        uint cond = BinOp(OpULessThan, tBool, curOff, pCount);
        b.EmitFunc(OpLoopMerge, lblExit, lblCont, 0u);
        b.EmitFunc(OpBranchConditional, cond, lblBody, lblExit);

        b.EmitFunc(OpLabel, lblBody);
        uint ts = IAdd(pFirst, curOff);

        var twMap = new Dictionary<uint, uint> { [1u] = ts };
        var xorSteps = xorPlan.Steps.ToDictionary(step => step.ResultMask);
        uint GetTw(uint mask)
        {
            if (twMap.TryGetValue(mask, out uint ex)) return ex;
            uint computed = BitOperations.IsPow2(mask)
                ? Rotl(ts, BitOperations.TrailingZeroCount(mask))
                : BXor(GetTw(xorSteps[mask].LeftMask), GetTw(xorSteps[mask].RightMask));
            twMap[mask] = computed;
            return computed;
        }

        uint shA = Cu(0x67452301u), shB = Cu(0xEFCDAB89u), shC = Cu(0x98BADCFEu), shD = Cu(0x10325476u), shE = Cu(0xC3D2E1F0u);
        for (int t = 0; t < 5; t++)
        {
            uint w = t == 1 ? IAdd(ts, Cu(constants[0])) : Cu(templateFixed[t]);
            uint nx = IAdd(IAdd(shE, MixOp(0, shB, shC, shD)), IAdd(Rotl(shA, 5), w));
            shE = shD; shD = shC; shC = Rotl(shB, 30); shB = shA; shA = nx;
        }

        uint[] la = { shA, shA, shA, shA };
        uint[] lb = { shB, shB, shB, shB };
        uint[] lc = { shC, shC, shC, shC };
        uint[] ld = { shD, shD, shD, shD };
        uint[] le = { shE, shE, shE, shE };

        uint base5 = IAdd(IAdd(shE, MixOp(0, shB, shC, shD)), Rotl(shA, 5));
        uint c5 = Rotl(shB, 30);
        for (int lane = 0; lane < 4; lane++)
        {
            le[lane] = shD; ld[lane] = shC; lc[lane] = c5; lb[lane] = shA; la[lane] = IAdd(base5, wVecs[5][lane]);
        }

        uint base6 = IAdd(le[0], MixOp(0, lb[0], lc[0], ld[0]));
        uint c6 = Rotl(lb[0], 30);
        for (int lane = 0; lane < 4; lane++)
        {
            uint nx = IAdd(IAdd(base6, Rotl(la[lane], 5)), wVecs[6][lane]);
            le[lane] = ld[lane]; ld[lane] = lc[lane]; lc[lane] = c6; lb[lane] = la[lane]; la[lane] = nx;
        }

        for (int t = 7; t < Sha1ScheduleHelper.ScheduleRounds - 1; t++)
        {
            uint mask = masks[t];
            int phase = t / 20;
            uint kv = Cu(constants[phase]);
            uint tw = mask == 0u ? c0 : GetTw(mask);

            if (t == 75)
            {
                uint tw76 = c0;
                if (anyRuleNeedsH3)
                {
                    uint rem76 = masks[76];
                    var parts = new List<uint>(4);
                    while (rem76 != 0u)
                    {
                        uint bit = rem76 & (~rem76 + 1u);
                        rem76 ^= bit;
                        parts.Add(GetTw(bit));
                    }
                    tw76 = parts[0];
                    for (int p = 1; p < parts.Count; p++) tw76 = BXor(tw76, parts[p]);
                }

                uint ComputeA77Nk(int l, uint a76Val)
                {
                    uint c76 = Rotl(lb[l], 30);
                    return IAdd(IAdd(IAdd(ld[l], MixOp(3, la[l], c76, lc[l])), Rotl(a76Val, 5)), BXor(wVecs[76][l], tw76));
                }

                uint CheckHigh(KeyIdRule r, uint a77NkVal, uint h3Cooked) =>
                    r.MaskHigh == 0u
                        ? cTrue
                        : r.MaskHigh == 0xFFFFFFFFu
                            ? IEq(a77NkVal, Cu(FoldNoK3(r.TargetHigh, 0x10325476u)))
                            : IEq(BAnd(h3Cooked, Cu(r.MaskHigh)), Cu(r.TargetHigh));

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
                    uint t1 = IAdd(IAdd(le[lane], MixOp(3, lb[lane], lc[lane], ld[lane])), Rotl(la[lane], 5));
                    uint a76Nk = IAdd(t1, BXor(wVecs[75][lane], tw));

                    uint a76Shared = (needsH4 || pureHigh.Length > 0) ? IAdd(a76Nk, kv) : 0u;
                    uint h4Shared = needsH4 ? IAdd(Rotl(a76Shared, 30), Cu(0xC3D2E1F0u)) : 0u;

                    uint a77Shared = 0u;
                    uint h3Shared = 0u;
                    bool hasPriorMatchState = false;
                    if (pureHigh.Length > 0)
                    {
                        a77Shared = ComputeA77Nk(lane, a76Shared);
                        if (pureNeedsCookedH3)
                        {
                            h3Shared = IAdd(Rotl(IAdd(a77Shared, kv), 30), Cu(0x10325476u));
                        }
                        uint pureCond = CheckHigh(pureHigh[0], a77Shared, h3Shared);
                        for (int i = 1; i < pureHigh.Length; i++)
                        {
                            pureCond = LOr(pureCond, CheckHigh(pureHigh[i], a77Shared, h3Shared));
                        }
                        b.EmitFunc(OpStore, vMatched, pureCond);
                        hasPriorMatchState = true;
                    }
                    else
                    {
                        b.EmitFunc(OpStore, vMatched, cFalse);
                    }

                    foreach (KeyIdRule[] grp in lowGroups)
                    {
                        bool isFullLowGrp = grp[0].MaskLow == 0xFFFFFFFFu;
                        uint mLow = grp[0].MaskLow;
                        uint hmGate = isFullLowGrp ? 0u : BAnd(h4Shared, Cu(mLow));

                        uint grpGate = isFullLowGrp
                            ? IEq(a76Nk, Cu(FoldNoK3(grp[0].TargetLow, 0xC3D2E1F0u)))
                            : IEq(hmGate, Cu(grp[0].TargetLow));
                        for (int i = 1; i < grp.Length; i++)
                        {
                            uint nextEq = isFullLowGrp
                                ? IEq(a76Nk, Cu(FoldNoK3(grp[i].TargetLow, 0xC3D2E1F0u)))
                                : IEq(hmGate, Cu(grp[i].TargetLow));
                            grpGate = LOr(grpGate, nextEq);
                        }

                        // P1 Cold-OR: keep vMatched completely off the 99.99%+ rejected hot path by
                        // branching solely on grpGate and OR-accumulating vMatched inside the cold block.
                        uint lGrpHit = b.NewId(), lAfterGrp = b.NewId();
                        b.EmitFunc(OpSelectionMerge, lAfterGrp, 0u);
                        b.EmitFunc(OpBranchConditional, grpGate, lGrpHit, lAfterGrp);

                        b.EmitFunc(OpLabel, lGrpHit);
                        bool grpNeedsA77 = grp.Any(static r => r.MaskHigh != 0u);
                        bool grpNeedsCookedH3 = grp.Any(static r => r.MaskHigh != 0u && r.MaskHigh != 0xFFFFFFFFu);

                        uint a77Use = a77Shared;
                        if (grpNeedsA77 && pureHigh.Length == 0)
                        {
                            uint a76Use = (needsH4 || pureHigh.Length > 0) ? a76Shared : IAdd(a76Nk, kv);
                            a77Use = ComputeA77Nk(lane, a76Use);
                        }
                        uint h3Use = h3Shared;
                        if (grpNeedsCookedH3 && !pureNeedsCookedH3)
                        {
                            h3Use = IAdd(Rotl(IAdd(a77Use, kv), 30), Cu(0x10325476u));
                        }

                        uint grpMatch;
                        if (grp.Length == 1)
                        {
                            grpMatch = CheckHigh(grp[0], a77Use, h3Use);
                        }
                        else
                        {
                            uint hmBody = isFullLowGrp ? 0u : BAnd(h4Shared, Cu(mLow));
                            uint? comb = null;
                            for (int i = 0; i < grp.Length; i++)
                            {
                                KeyIdRule r = grp[i];
                                uint lcnd = isFullLowGrp
                                    ? IEq(a76Nk, Cu(FoldNoK3(r.TargetLow, 0xC3D2E1F0u)))
                                    : IEq(hmBody, Cu(r.TargetLow));
                                uint cnd = r.MaskHigh == 0u ? lcnd : LAnd(lcnd, CheckHigh(r, a77Use, h3Use));
                                comb = comb.HasValue ? LOr(comb.Value, cnd) : cnd;
                            }
                            grpMatch = comb!.Value;
                        }

                        if (hasPriorMatchState)
                        {
                            uint prevM = b.NewId(); b.EmitFunc(OpLoad, tBool, prevM, vMatched);
                            b.EmitFunc(OpStore, vMatched, LOr(prevM, grpMatch));
                        }
                        else
                        {
                            b.EmitFunc(OpStore, vMatched, grpMatch);
                        }
                        hasPriorMatchState = true;
                        b.EmitFunc(OpBranch, lAfterGrp);
                        b.EmitFunc(OpLabel, lAfterGrp);
                    }

                    uint didMatch = b.NewId(); b.EmitFunc(OpLoad, tBool, didMatch, vMatched);
                    uint lStore = b.NewId(), lAfterLane = b.NewId();
                    b.EmitFunc(OpSelectionMerge, lAfterLane, 0u);
                    b.EmitFunc(OpBranchConditional, didMatch, lStore, lAfterLane);

                    b.EmitFunc(OpLabel, lStore);
                    uint slot = IMul(Cu((uint)lane), IAdd(pCap, c1));
                    uint pCntPtr = b.NewId(); b.EmitFunc(OpAccessChain, tPtrSsboU32, pCntPtr, vSsbo, c0, slot);
                    uint isFindOne = BinOp(OpINotEqual, tBool, pMode, c0);
                    uint lCas = b.NewId(), lAdd = b.NewId(), lGotIdx = b.NewId();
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
                    uint lWr = b.NewId(), lDoneSt = b.NewId();
                    b.EmitFunc(OpSelectionMerge, lDoneSt, 0u);
                    b.EmitFunc(OpBranchConditional, inCap, lWr, lDoneSt);

                    b.EmitFunc(OpLabel, lWr);
                    uint outPos = IAdd(slot, IAdd(c1, gotIdx));
                    uint pOutPtr = b.NewId(); b.EmitFunc(OpAccessChain, tPtrSsboU32, pOutPtr, vSsbo, c0, outPos);
                    b.EmitFunc(OpStore, pOutPtr, ts);
                    b.EmitFunc(OpBranch, lDoneSt);

                    b.EmitFunc(OpLabel, lDoneSt);
                    b.EmitFunc(OpBranch, lAfterLane);
                    b.EmitFunc(OpLabel, lAfterLane);
                }
                continue;
            }

            for (int lane = 0; lane < 4; lane++)
            {
                uint mixVal = MixOp(phase, lb[lane], lc[lane], ld[lane]);
                uint em = enableNvidiaImadOffload ? IAdd(IMul(le[lane], vOne), mixVal) : IAdd(le[lane], mixVal);
                uint t1 = IAdd(em, Rotl(la[lane], 5));
                uint bw = t is 14 or 15 ? Cu(templateFixed[t]) : wVecs[t][lane];
                uint wordVal = mask == 0u
                    ? bw
                    : (enableNvidiaImadOffload ? IAdd(IMul(BXor(bw, tw), vOne), kv) : IAdd(BXor(bw, tw), kv));
                uint nx = enableNvidiaImadOffload ? IAdd(IMul(t1, vOne), wordVal) : IAdd(t1, wordVal);
                le[lane] = ld[lane]; ld[lane] = lc[lane]; lc[lane] = Rotl(lb[lane], 30); lb[lane] = la[lane]; la[lane] = nx;
            }
        }

        b.EmitFunc(OpBranch, lblCont);
        b.EmitFunc(OpLabel, lblCont);
        b.EmitFunc(OpStore, vOff, IAdd(curOff, pStride));
        b.EmitFunc(OpBranch, lblHdr);

        b.EmitFunc(OpLabel, lblExit);
        b.EmitFunc(OpReturn);
        b.EmitFunc(OpFunctionEnd);

        return b.Assemble(fnMain, workgroupSize, vGid);
    }

    private static byte[] BuildSpirvCore(int workgroupSize, bool includeMultiRule, bool enableNvidiaImadOffload = false)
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
        for (uint i = 0; i <= 80u; i++) Cu(i);
        Cu(0xFFu);
        Cu(0xFFFFu);
        Cu(0xFFFFFFFFu);
        Cu(0x10u);
        Cu(0x20u);
        Cu(0x40u);
        Cu(0x80u);
        Cu(0x100u);
        Cu(0xC0u);
        Cu(0xF0F0F0F0u);
        Cu(0x0F0F0F0Fu);
        Cu(0x00FF00FFu);
        Cu(0x000000FFu);
        Cu(0x0000FF00u);
        Cu(0x00FF0000u);
        Cu(0xFF000000u);
        Cu(PatternPlan.BloomHashMul1);
        Cu(PatternPlan.BloomHashMul2);
        Cu(unchecked(0u - constants[3]));
        Cu(unchecked(0u - 0xC3D2E1F0u));
        Cu(unchecked(0u - 0x10325476u));
        Cu(0x67452301u);
        Cu(0xEFCDAB89u);
        Cu(0x98BADCFEu);
        Cu(0x10325476u);
        Cu(0xC3D2E1F0u);
        for (int i = 0; i < constants.Length; i++) Cu(constants[i]);
        for (int i = 0; i < templateFixed.Length; i++) Cu(templateFixed[i]);

        uint c0 = Cu(0u);
        uint c1 = Cu(1u);
        uint c2 = Cu(2u);
        uint c3 = Cu(3u);
        uint c4 = Cu(4u);
        uint cShift5 = Cu(5u);
        uint c8 = Cu(8u);
        uint c16 = Cu(16u);
        uint c22 = Cu(22u);
        uint c28 = Cu(28u);
        uint c31 = Cu(31u);
        uint c64 = Cu(64u);
        uint c77 = Cu(77u);
        uint cMask8 = Cu(0xFFu);
        uint cMask16 = Cu(0xFFFFu);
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

        uint LNot(uint x)
        {
            uint r = b.NewId();
            b.EmitFunc(OpLogicalNot, tBool, r, x);
            return r;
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
        uint vLowOk = b.NewId(); b.EmitFunc(OpVariable, tPtrFnBool, vLowOk, StorageClassFunction);
        uint vHighOk = b.NewId(); b.EmitFunc(OpVariable, tPtrFnBool, vHighOk, StorageClassFunction);

        uint vRuleIdx = 0, vMatched = 0, vCandOk = 0, vBroadOk = 0, vNarrowOk = 0, vExtLowPassMask = 0, vExtTmpOk = 0;
        if (includeMultiRule)
        {
            vRuleIdx = b.NewId(); b.EmitFunc(OpVariable, tPtrFnU32, vRuleIdx, StorageClassFunction);
            vMatched = b.NewId(); b.EmitFunc(OpVariable, tPtrFnBool, vMatched, StorageClassFunction);
            vCandOk = b.NewId(); b.EmitFunc(OpVariable, tPtrFnBool, vCandOk, StorageClassFunction);
            vBroadOk = b.NewId(); b.EmitFunc(OpVariable, tPtrFnBool, vBroadOk, StorageClassFunction);
            vNarrowOk = b.NewId(); b.EmitFunc(OpVariable, tPtrFnBool, vNarrowOk, StorageClassFunction);
            vExtLowPassMask = b.NewId(); b.EmitFunc(OpVariable, tPtrFnU32, vExtLowPassMask, StorageClassFunction);
            vExtTmpOk = b.NewId(); b.EmitFunc(OpVariable, tPtrFnBool, vExtTmpOk, StorageClassFunction);
        }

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
        uint vOne = c1;
        if (enableNvidiaImadOffload)
        {
            uint isImpossible = BinOp(OpIEqual, tBool, pMode, cAllOnes);
            vOne = b.NewId();
            b.EmitFunc(OpSelect, tU32, vOne, isImpossible, pFirst, c1);
        }
        uint tLowNoK3 = IAdd(Rotl(IAdd(pTargetLow, Cu(unchecked(0u - 0xC3D2E1F0u))), 2), cNegK3);
        uint tHighNoK3 = IAdd(Rotl(IAdd(pTargetHigh, Cu(unchecked(0u - 0x10325476u))), 2), cNegK3);
        uint isFullLow = BinOp(OpIEqual, tBool, pMaskLow, cAllOnes);
        uint isZeroLow = BinOp(OpIEqual, tBool, pMaskLow, c0);
        uint isZeroHigh = BinOp(OpIEqual, tBool, pMaskHigh, c0);
        uint isFullHigh = BinOp(OpIEqual, tBool, pMaskHigh, cAllOnes);

        uint pKVec = b.NewId(); b.EmitFunc(OpAccessChain, tPtrUboUVec4, pKVec, vUbo, c1);
        uint kVec = b.NewId(); b.EmitFunc(OpLoad, tUVec4, kVec, pKVec);
        uint[] ks = new uint[4];
        for (uint comp = 0; comp < 4u; comp++)
        {
            ks[comp] = Extract(kVec, comp);
        }

        // Hoist key-schedule UBO loads into uniform entry block for zero redundant loop loads.
        var wVecs = new uint[Sha1ScheduleHelper.ScheduleRounds][];
        for (int t = 5; t < Sha1ScheduleHelper.ScheduleRounds; t++)
        {
            if (t is 14 or 15) continue;
            uint pw = b.NewId(); b.EmitFunc(OpAccessChain, tPtrUboUVec4, pw, vUbo, c0, Cu((uint)t));
            uint wv = b.NewId(); b.EmitFunc(OpLoad, tUVec4, wv, pw);
            wVecs[t] = [Extract(wv, 0u), Extract(wv, 1u), Extract(wv, 2u), Extract(wv, 3u)];
        }

        uint ruleCount = 0, commonLowMask = 0, filterFlags = 0, pureHighNibMask = 0;
        uint pureHighEnd = 0, broadEnd = 0, broadNibMask = 0;
        uint isSingleRule = 0, isExtendedBool = 0, useBloomBool = 0, useBroadNibBool = 0, usePureHighNibBool = 0;
        uint hasPureHighBool = 0, hasBroadBool = 0, hasNarrowBool = 0;

        if (includeMultiRule)
        {
            uint pRuleHdr = b.NewId(); b.EmitFunc(OpAccessChain, tPtrUboUVec4, pRuleHdr, vUbo, c2);
            uint ruleHdrVec = b.NewId(); b.EmitFunc(OpLoad, tUVec4, ruleHdrVec, pRuleHdr);
            ruleCount = Extract(ruleHdrVec, 0u);
            commonLowMask = Extract(ruleHdrVec, 1u);
            uint hdrFlags = Extract(ruleHdrVec, 2u);
            uint sliceBounds = Extract(ruleHdrVec, 3u);

            filterFlags = BAnd(hdrFlags, cMask16);
            pureHighNibMask = Shr(hdrFlags, c16);
            pureHighEnd = BAnd(sliceBounds, cMask8);
            broadEnd = BAnd(Shr(sliceBounds, c8), cMask8);
            broadNibMask = Shr(sliceBounds, c16);

            isExtendedBool = BinOp(OpINotEqual, tBool, BAnd(filterFlags, c16), c0);
            isSingleRule = BinOp(OpLogicalAnd, tBool, LNot(isExtendedBool), BinOp(OpIEqual, tBool, ruleCount, c1));
            useBloomBool = BinOp(OpINotEqual, tBool, BAnd(filterFlags, c2), c0);
            useBroadNibBool = BinOp(OpINotEqual, tBool, BAnd(filterFlags, c4), c0);
            usePureHighNibBool = BinOp(OpINotEqual, tBool, BAnd(filterFlags, c8), c0);
            hasPureHighBool = BinOp(OpUGreaterThan, tBool, pureHighEnd, c0);
            hasBroadBool = BinOp(OpUGreaterThan, tBool, broadEnd, pureHighEnd);
            hasNarrowBool = BinOp(OpUGreaterThan, tBool, ruleCount, broadEnd);
        }

        b.EmitFunc(OpBranch, lblHdr);
        b.EmitFunc(OpLabel, lblHdr);
        uint curOff = b.NewId(); b.EmitFunc(OpLoad, tU32, curOff, vOff);
        uint cond = BinOp(OpULessThan, tBool, curOff, pCount);
        b.EmitFunc(OpLoopMerge, lblExit, lblCont, 0u);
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

            uint computed = BitOperations.IsPow2(mask)
                ? Rotl(ts, BitOperations.TrailingZeroCount(mask))
                : BXor(GetTimestampWord(xorSteps[mask].LeftMask), GetTimestampWord(xorSteps[mask].RightMask));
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
        uint base5 = IAdd(IAdd(shE, MixOp(0, shB, shC, shD)), Rotl(shA, 5));
        uint c5 = Rotl(shB, 30);
        for (int lane = 0; lane < 4; lane++)
        {
            le[lane] = shD;
            ld[lane] = shC;
            lc[lane] = c5;
            lb[lane] = shA;
            la[lane] = IAdd(base5, wVecs[5][lane]);
        }

        // Round 6 shared base6 & c6
        uint base6 = IAdd(le[0], MixOp(0, lb[0], lc[0], ld[0]));
        uint c6 = Rotl(lb[0], 30);
        for (int lane = 0; lane < 4; lane++)
        {
            uint nx = IAdd(IAdd(base6, Rotl(la[lane], 5)), wVecs[6][lane]);
            le[lane] = ld[lane];
            ld[lane] = lc[lane];
            lc[lane] = c6;
            lb[lane] = la[lane];
            la[lane] = nx;
        }

        void EmitAtomicStore(int laneIdx)
        {
            uint slot = IMul(Cu((uint)laneIdx), IAdd(pCap, c1));
            uint pCntPtr = b.NewId(); b.EmitFunc(OpAccessChain, tPtrSsboU32, pCntPtr, vSsbo, c0, slot);
            uint isFindOne = BinOp(OpINotEqual, tBool, pMode, c0);
            uint lCas = b.NewId(), lAdd = b.NewId(), lGotIdx = b.NewId();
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
            uint lWriteTs = b.NewId(), lDoneStore = b.NewId();
            b.EmitFunc(OpSelectionMerge, lDoneStore, 0u);
            b.EmitFunc(OpBranchConditional, inCap, lWriteTs, lDoneStore);

            b.EmitFunc(OpLabel, lWriteTs);
            uint outPos = IAdd(slot, IAdd(c1, gotIdx));
            uint pOutPtr = b.NewId(); b.EmitFunc(OpAccessChain, tPtrSsboU32, pOutPtr, vSsbo, c0, outPos);
            b.EmitFunc(OpStore, pOutPtr, ts);
            b.EmitFunc(OpBranch, lDoneStore);

            b.EmitFunc(OpLabel, lDoneStore);
        }

        for (int t = 7; t < Sha1ScheduleHelper.ScheduleRounds - 1; t++)
        {
            uint mask = masks[t];
            int phase = t / 20;
            uint kv = ks[phase];
            uint tw = mask == 0u ? c0 : GetTimestampWord(mask);

            if (t == 75)
            {
                uint mask76Remaining = masks[76];
                var mask76Shifts = new List<uint>(4);
                while (mask76Remaining != 0u)
                {
                    uint bit = mask76Remaining & (~mask76Remaining + 1u);
                    mask76Remaining ^= bit;
                    mask76Shifts.Add(GetTimestampWord(bit));
                }

                uint ComputeA77NkForLane(int laneIdx, uint a76FullVal)
                {
                    uint c76 = Rotl(lb[laneIdx], 30);
                    uint tw76 = mask76Shifts[0];
                    for (int sIdx = 1; sIdx < mask76Shifts.Count; sIdx++)
                    {
                        tw76 = BXor(tw76, mask76Shifts[sIdx]);
                    }
                    return IAdd(
                        IAdd(IAdd(ld[laneIdx], MixOp(3, la[laneIdx], c76, lc[laneIdx])), Rotl(a76FullVal, 5)),
                        BXor(wVecs[76][laneIdx], tw76));
                }

                void EmitSingleRuleLaneCheck(int laneIdx, uint a76Nk, Action onMatched)
                {
                    // True short-circuit: when pMaskLow == 0xFFFFFFFF, never compute a76+kv, rotl30, or +0xC3D2E1F0!
                    uint lFastLow = b.NewId(), lMaskedLow = b.NewId(), lAfterLow = b.NewId();
                    b.EmitFunc(OpSelectionMerge, lAfterLow, 0u);
                    b.EmitFunc(OpBranchConditional, isFullLow, lFastLow, lMaskedLow);

                    b.EmitFunc(OpLabel, lFastLow);
                    b.EmitFunc(OpStore, vLowOk, BinOp(OpIEqual, tBool, a76Nk, tLowNoK3));
                    b.EmitFunc(OpBranch, lAfterLow);

                    b.EmitFunc(OpLabel, lMaskedLow);
                    uint a76M = IAdd(a76Nk, kv);
                    uint h4M = IAdd(Rotl(a76M, 30), Cu(0xC3D2E1F0u));
                    uint mEq = BinOp(OpIEqual, tBool, BAnd(h4M, pMaskLow), pTargetLow);
                    b.EmitFunc(OpStore, vLowOk, BinOp(OpLogicalOr, tBool, isZeroLow, mEq));
                    b.EmitFunc(OpBranch, lAfterLow);

                    b.EmitFunc(OpLabel, lAfterLow);
                    uint lowPassed = b.NewId(); b.EmitFunc(OpLoad, tBool, lowPassed, vLowOk);
                    uint lHighChk = b.NewId(), lLaneDone = b.NewId();
                    b.EmitFunc(OpSelectionMerge, lLaneDone, 0u);
                    b.EmitFunc(OpBranchConditional, lowPassed, lHighChk, lLaneDone);

                    b.EmitFunc(OpLabel, lHighChk);
                    b.EmitFunc(OpStore, vHighOk, cTrue);
                    uint lEvalH3 = b.NewId(), lAfterEvalH3 = b.NewId();
                    b.EmitFunc(OpSelectionMerge, lAfterEvalH3, 0u);
                    b.EmitFunc(OpBranchConditional, isZeroHigh, lAfterEvalH3, lEvalH3);

                    b.EmitFunc(OpLabel, lEvalH3);
                    uint a76Full = IAdd(a76Nk, kv);
                    uint a77Nk = ComputeA77NkForLane(laneIdx, a76Full);
                    uint fastHighEq = BinOp(OpIEqual, tBool, a77Nk, tHighNoK3);
                    uint h3Val = IAdd(Rotl(IAdd(a77Nk, kv), 30), Cu(0x10325476u));
                    uint maskedHighEq = BinOp(OpIEqual, tBool, BAnd(h3Val, pMaskHigh), pTargetHigh);
                    uint highOk = b.NewId();
                    b.EmitFunc(OpSelect, tBool, highOk, isFullHigh, fastHighEq, maskedHighEq);
                    b.EmitFunc(OpStore, vHighOk, highOk);
                    b.EmitFunc(OpBranch, lAfterEvalH3);

                    b.EmitFunc(OpLabel, lAfterEvalH3);
                    uint highPassed = b.NewId(); b.EmitFunc(OpLoad, tBool, highPassed, vHighOk);
                    uint lHighMatched = b.NewId(), lAfterHigh = b.NewId();
                    b.EmitFunc(OpSelectionMerge, lAfterHigh, 0u);
                    b.EmitFunc(OpBranchConditional, highPassed, lHighMatched, lAfterHigh);

                    b.EmitFunc(OpLabel, lHighMatched);
                    onMatched();
                    b.EmitFunc(OpBranch, lAfterHigh);

                    b.EmitFunc(OpLabel, lAfterHigh);
                    b.EmitFunc(OpBranch, lLaneDone);

                    b.EmitFunc(OpLabel, lLaneDone);
                }

                for (int lane = 0; lane < 4; lane++)
                {
                    uint t1 = IAdd(IAdd(le[lane], MixOp(phase, lb[lane], lc[lane], ld[lane])), Rotl(la[lane], 5));
                    uint a76Nk = IAdd(t1, BXor(wVecs[75][lane], tw));

                    if (!includeMultiRule)
                    {
                        EmitSingleRuleLaneCheck(lane, a76Nk, () => EmitAtomicStore(lane));
                        continue;
                    }

                    b.EmitFunc(OpStore, vMatched, cFalse);
                    uint lSingle = b.NewId(), lMulti = b.NewId(), lAfterMatch = b.NewId();
                    b.EmitFunc(OpSelectionMerge, lAfterMatch, 0u);
                    b.EmitFunc(OpBranchConditional, isSingleRule, lSingle, lMulti);

                    b.EmitFunc(OpLabel, lSingle);
                    EmitSingleRuleLaneCheck(lane, a76Nk, () => b.EmitFunc(OpStore, vMatched, cTrue));
                    b.EmitFunc(OpBranch, lAfterMatch);

                    // --- Multi-Rule Path (Extended or Three-Slice) ---
                    b.EmitFunc(OpLabel, lMulti);
                    uint a76Multi = IAdd(a76Nk, kv);
                    uint h4Multi = IAdd(Rotl(a76Multi, 30), Cu(0xC3D2E1F0u));

                    uint lExtPath = b.NewId(), lStdPath = b.NewId(), lAfterMultiKind = b.NewId();
                    b.EmitFunc(OpSelectionMerge, lAfterMultiKind, 0u);
                    b.EmitFunc(OpBranchConditional, isExtendedBool, lExtPath, lStdPath);

                    b.EmitFunc(OpLabel, lExtPath);
                    {
                        uint LoadExtFlags(uint rIdx)
                        {
                            uint vIdxBlm = Shr(rIdx, c2);
                            uint cIdxBlm = BAnd(rIdx, c3);
                            uint pBVec = b.NewId(); b.EmitFunc(OpAccessChain, tPtrUboUVec4, pBVec, vUbo, c3, vIdxBlm);
                            uint bVec = b.NewId(); b.EmitFunc(OpLoad, tUVec4, bVec, pBVec);
                            uint is0 = BinOp(OpIEqual, tBool, cIdxBlm, c0);
                            uint is2 = BinOp(OpIEqual, tBool, cIdxBlm, c2);
                            uint lt2 = BinOp(OpULessThan, tBool, cIdxBlm, c2);
                            uint s01 = b.NewId(); b.EmitFunc(OpSelect, tU32, s01, is0, Extract(bVec, 0u), Extract(bVec, 1u));
                            uint s23 = b.NewId(); b.EmitFunc(OpSelect, tU32, s23, is2, Extract(bVec, 2u), Extract(bVec, 3u));
                            uint res = b.NewId(); b.EmitFunc(OpSelect, tU32, res, lt2, s01, s23);
                            return res;
                        }

                        uint CheckExtLut(uint lutVecIdx, uint wordVal)
                        {
                            uint pLut = b.NewId(); b.EmitFunc(OpAccessChain, tPtrUboUVec4, pLut, vUbo, c4, lutVecIdx);
                            uint lVec = b.NewId(); b.EmitFunc(OpLoad, tUVec4, lVec, pLut);
                            uint cond = cTrue;
                            for (int k = 0; k < 4; k++)
                            {
                                uint lw = Extract(lVec, (uint)k);
                                uint nEven = k == 0 ? BAnd(wordVal, Cu(15u)) : BAnd(Shr(wordVal, Cu((uint)(k * 8))), Cu(15u));
                                uint nOdd = IAdd(c16, BAnd(Shr(wordVal, Cu((uint)(k * 8 + 4))), Cu(15u)));
                                uint bBoth = BAnd(BAnd(Shr(lw, nEven), Shr(lw, nOdd)), c1);
                                uint kOk = BinOp(OpLogicalOr, tBool, BinOp(OpIEqual, tBool, lw, cAllOnes), BinOp(OpINotEqual, tBool, bBoth, c0));
                                cond = k == 0 ? kOk : BinOp(OpLogicalAnd, tBool, cond, kOk);
                            }
                            return cond;
                        }

                        uint RevNibbles(uint v)
                        {
                            uint bs = BOr(
                                BOr(BinOp(OpShiftLeftLogical, tU32, BAnd(v, Cu(0x000000FFu)), Cu(24u)),
                                    BinOp(OpShiftLeftLogical, tU32, BAnd(v, Cu(0x0000FF00u)), Cu(8u))),
                                BOr(Shr(BAnd(v, Cu(0x00FF0000u)), Cu(8u)),
                                    Shr(BAnd(v, Cu(0xFF000000u)), Cu(24u))));
                            return BOr(BinOp(OpShiftLeftLogical, tU32, BAnd(bs, Cu(0x0F0F0F0Fu)), c4),
                                       Shr(BAnd(bs, Cu(0xF0F0F0F0u)), c4));
                        }

                        uint ge10Low = BAnd(h4Multi, BOr(BinOp(OpShiftLeftLogical, tU32, h4Multi, c1), BinOp(OpShiftLeftLogical, tU32, h4Multi, c2)));
                        b.EmitFunc(OpStore, vExtLowPassMask, c0);
                        b.EmitFunc(OpStore, vRuleIdx, c0);

                        uint lELHdr = b.NewId(), lELBody = b.NewId(), lELFixedOk = b.NewId(), lELSwarChk = b.NewId(), lELSwarAfter = b.NewId();
                        uint lELLutChk = b.NewId(), lELLutAfter = b.NewId(), lELLowPass = b.NewId(), lELBreak = b.NewId(), lELSetBit = b.NewId(), lELNext = b.NewId(), lELCont = b.NewId(), lELExit = b.NewId();
                        b.EmitFunc(OpBranch, lELHdr);
                        b.EmitFunc(OpLabel, lELHdr);
                        uint rEL = b.NewId(); b.EmitFunc(OpLoad, tU32, rEL, vRuleIdx);
                        uint elCond = BinOp(OpULessThan, tBool, rEL, ruleCount);
                        b.EmitFunc(OpLoopMerge, lELExit, lELCont, 0u);
                        b.EmitFunc(OpBranchConditional, elCond, lELBody, lELExit);

                        b.EmitFunc(OpLabel, lELBody);
                        uint extF = LoadExtFlags(rEL);
                        uint ruleBase = BinOp(OpShiftLeftLogical, tU32, rEL, c2);
                        uint pW0 = b.NewId(); b.EmitFunc(OpAccessChain, tPtrUboUVec4, pW0, vUbo, c4, ruleBase);
                        uint w0 = b.NewId(); b.EmitFunc(OpLoad, tUVec4, w0, pW0);
                        uint hasLowFix = BinOp(OpINotEqual, tBool, BAnd(extF, c4), c0);
                        uint fixEq = BinOp(OpIEqual, tBool, BAnd(h4Multi, Extract(w0, 0u)), Extract(w0, 1u));
                        uint lowFixOk = BinOp(OpLogicalOr, tBool, LNot(hasLowFix), fixEq);
                        b.EmitFunc(OpStore, vExtTmpOk, lowFixOk);
                        b.EmitFunc(OpSelectionMerge, lELSwarAfter, 0u);
                        b.EmitFunc(OpBranchConditional, lowFixOk, lELSwarChk, lELSwarAfter);

                        b.EmitFunc(OpLabel, lELSwarChk);
                        uint hasLowSwar = BinOp(OpINotEqual, tBool, BAnd(extF, c8), c0);
                        uint swDec = BinOp(OpIEqual, tBool, BAnd(ge10Low, Extract(w0, 2u)), c0);
                        uint aLow = Extract(w0, 3u);
                        uint swAlpha = BinOp(OpIEqual, tBool, BAnd(ge10Low, aLow), aLow);
                        uint swOk = BinOp(OpLogicalOr, tBool, LNot(hasLowSwar), BinOp(OpLogicalAnd, tBool, swDec, swAlpha));
                        b.EmitFunc(OpStore, vExtTmpOk, swOk);
                        b.EmitFunc(OpBranch, lELSwarAfter);

                        b.EmitFunc(OpLabel, lELSwarAfter);
                        uint afterSwar = b.NewId(); b.EmitFunc(OpLoad, tBool, afterSwar, vExtTmpOk);
                        uint needLut = BinOp(OpLogicalAnd, tBool, afterSwar, BinOp(OpINotEqual, tBool, BAnd(extF, c16), c0));
                        b.EmitFunc(OpSelectionMerge, lELLutAfter, 0u);
                        b.EmitFunc(OpBranchConditional, needLut, lELLutChk, lELLutAfter);

                        b.EmitFunc(OpLabel, lELLutChk);
                        uint lutOk = CheckExtLut(IAdd(ruleBase, c2), h4Multi);
                        b.EmitFunc(OpStore, vExtTmpOk, lutOk);
                        b.EmitFunc(OpBranch, lELLutAfter);

                        b.EmitFunc(OpLabel, lELLutAfter);
                        uint lowFinalOk = b.NewId(); b.EmitFunc(OpLoad, tBool, lowFinalOk, vExtTmpOk);
                        b.EmitFunc(OpSelectionMerge, lELNext, 0u);
                        b.EmitFunc(OpBranchConditional, lowFinalOk, lELLowPass, lELNext);

                        b.EmitFunc(OpLabel, lELLowPass);
                        uint ruleNeedsHigh = BinOp(OpINotEqual, tBool, BAnd(extF, Cu(0x100u)), c0);
                        b.EmitFunc(OpSelectionMerge, lELFixedOk, 0u);
                        b.EmitFunc(OpBranchConditional, ruleNeedsHigh, lELSetBit, lELBreak);

                        b.EmitFunc(OpLabel, lELBreak);
                        b.EmitFunc(OpStore, vMatched, cTrue);
                        b.EmitFunc(OpBranch, lELExit);

                        b.EmitFunc(OpLabel, lELSetBit);
                        uint prevLP = b.NewId(); b.EmitFunc(OpLoad, tU32, prevLP, vExtLowPassMask);
                        b.EmitFunc(OpStore, vExtLowPassMask, BOr(prevLP, BinOp(OpShiftLeftLogical, tU32, c1, rEL)));
                        b.EmitFunc(OpBranch, lELFixedOk);

                        b.EmitFunc(OpLabel, lELFixedOk);
                        b.EmitFunc(OpBranch, lELNext);

                        b.EmitFunc(OpLabel, lELNext);
                        b.EmitFunc(OpBranch, lELCont);

                        b.EmitFunc(OpLabel, lELCont);
                        b.EmitFunc(OpStore, vRuleIdx, IAdd(rEL, c1));
                        b.EmitFunc(OpBranch, lELHdr);

                        b.EmitFunc(OpLabel, lELExit);
                        uint matchedAfterLow = b.NewId(); b.EmitFunc(OpLoad, tBool, matchedAfterLow, vMatched);
                        uint lpAfterLow = b.NewId(); b.EmitFunc(OpLoad, tU32, lpAfterLow, vExtLowPassMask);
                        uint needExtHigh = BinOp(OpLogicalAnd, tBool, LNot(matchedAfterLow), BinOp(OpINotEqual, tBool, lpAfterLow, c0));
                        uint lELHighRun = b.NewId(), lELHighDone = b.NewId();
                        b.EmitFunc(OpSelectionMerge, lELHighDone, 0u);
                        b.EmitFunc(OpBranchConditional, needExtHigh, lELHighRun, lELHighDone);

                        b.EmitFunc(OpLabel, lELHighRun);
                        uint a77ExtNk = ComputeA77NkForLane(lane, a76Multi);
                        uint h3Ext = IAdd(Rotl(IAdd(a77ExtNk, kv), 30), Cu(0x10325476u));
                        uint ge10High = BAnd(h3Ext, BOr(BinOp(OpShiftLeftLogical, tU32, h3Ext, c1), BinOp(OpShiftLeftLogical, tU32, h3Ext, c2)));
                        uint h4RevExt = RevNibbles(h4Multi);
                        b.EmitFunc(OpStore, vRuleIdx, c0);
                        uint lEHHdr = b.NewId(), lEHBody = b.NewId(), lEHCheck = b.NewId(), lEHTwin = b.NewId(), lEHNotTwin = b.NewId();
                        uint lEHPal = b.NewId(), lEHNone = b.NewId(), lEHNoneSwar = b.NewId(), lEHNoneSwarAfter = b.NewId(), lEHNoneLut = b.NewId(), lEHNoneLutAfter = b.NewId();
                        uint lEHAfterPal = b.NewId(), lEHAfterMode = b.NewId(), lEHHit = b.NewId(), lEHNextInner = b.NewId(), lEHNext = b.NewId(), lEHCont = b.NewId(), lEHExit = b.NewId();

                        b.EmitFunc(OpBranch, lEHHdr);
                        b.EmitFunc(OpLabel, lEHHdr);
                        uint rEH = b.NewId(); b.EmitFunc(OpLoad, tU32, rEH, vRuleIdx);
                        uint ehCond = BinOp(OpULessThan, tBool, rEH, ruleCount);
                        b.EmitFunc(OpLoopMerge, lEHExit, lEHCont, 0u);
                        b.EmitFunc(OpBranchConditional, ehCond, lEHBody, lEHExit);

                        b.EmitFunc(OpLabel, lEHBody);
                        uint inMask = BinOp(OpINotEqual, tBool, BAnd(lpAfterLow, BinOp(OpShiftLeftLogical, tU32, c1, rEH)), c0);
                        b.EmitFunc(OpSelectionMerge, lEHNext, 0u);
                        b.EmitFunc(OpBranchConditional, inMask, lEHCheck, lEHNext);

                        b.EmitFunc(OpLabel, lEHCheck);
                        uint extFH = LoadExtFlags(rEH);
                        uint sMode = BAnd(extFH, c3);
                        uint isTwin = BinOp(OpIEqual, tBool, sMode, c1);
                        b.EmitFunc(OpSelectionMerge, lEHAfterMode, 0u);
                        b.EmitFunc(OpBranchConditional, isTwin, lEHTwin, lEHNotTwin);

                        b.EmitFunc(OpLabel, lEHTwin);
                        b.EmitFunc(OpStore, vExtTmpOk, BinOp(OpIEqual, tBool, h3Ext, h4Multi));
                        b.EmitFunc(OpBranch, lEHAfterMode);

                        b.EmitFunc(OpLabel, lEHNotTwin);
                        uint isPal = BinOp(OpIEqual, tBool, sMode, c2);
                        b.EmitFunc(OpSelectionMerge, lEHAfterPal, 0u);
                        b.EmitFunc(OpBranchConditional, isPal, lEHPal, lEHNone);

                        b.EmitFunc(OpLabel, lEHPal);
                        b.EmitFunc(OpStore, vExtTmpOk, BinOp(OpIEqual, tBool, h3Ext, h4RevExt));
                        b.EmitFunc(OpBranch, lEHAfterPal);

                        b.EmitFunc(OpLabel, lEHNone);
                        uint ruleBaseH = BinOp(OpShiftLeftLogical, tU32, rEH, c2);
                        uint pW1 = b.NewId(); b.EmitFunc(OpAccessChain, tPtrUboUVec4, pW1, vUbo, c4, IAdd(ruleBaseH, c1));
                        uint w1 = b.NewId(); b.EmitFunc(OpLoad, tUVec4, w1, pW1);
                        uint hasHFix = BinOp(OpINotEqual, tBool, BAnd(extFH, Cu(0x20u)), c0);
                        uint hFixEq = BinOp(OpIEqual, tBool, BAnd(h3Ext, Extract(w1, 0u)), Extract(w1, 1u));
                        uint highFixOk = BinOp(OpLogicalOr, tBool, LNot(hasHFix), hFixEq);
                        b.EmitFunc(OpStore, vExtTmpOk, highFixOk);
                        b.EmitFunc(OpSelectionMerge, lEHNoneSwarAfter, 0u);
                        b.EmitFunc(OpBranchConditional, highFixOk, lEHNoneSwar, lEHNoneSwarAfter);

                        b.EmitFunc(OpLabel, lEHNoneSwar);
                        uint hasHS = BinOp(OpINotEqual, tBool, BAnd(extFH, Cu(0x40u)), c0);
                        uint swHDec = BinOp(OpIEqual, tBool, BAnd(ge10High, Extract(w1, 2u)), c0);
                        uint aHigh = Extract(w1, 3u);
                        uint swHAlpha = BinOp(OpIEqual, tBool, BAnd(ge10High, aHigh), aHigh);
                        uint swHOk = BinOp(OpLogicalOr, tBool, LNot(hasHS), BinOp(OpLogicalAnd, tBool, swHDec, swHAlpha));
                        b.EmitFunc(OpStore, vExtTmpOk, swHOk);
                        b.EmitFunc(OpBranch, lEHNoneSwarAfter);

                        b.EmitFunc(OpLabel, lEHNoneSwarAfter);
                        uint afterHSwar = b.NewId(); b.EmitFunc(OpLoad, tBool, afterHSwar, vExtTmpOk);
                        uint needHLut = BinOp(OpLogicalAnd, tBool, afterHSwar, BinOp(OpINotEqual, tBool, BAnd(extFH, Cu(0x80u)), c0));
                        b.EmitFunc(OpSelectionMerge, lEHNoneLutAfter, 0u);
                        b.EmitFunc(OpBranchConditional, needHLut, lEHNoneLut, lEHNoneLutAfter);

                        b.EmitFunc(OpLabel, lEHNoneLut);
                        uint lutHOk = CheckExtLut(IAdd(ruleBaseH, c3), h3Ext);
                        b.EmitFunc(OpStore, vExtTmpOk, lutHOk);
                        b.EmitFunc(OpBranch, lEHNoneLutAfter);

                        b.EmitFunc(OpLabel, lEHNoneLutAfter);
                        b.EmitFunc(OpBranch, lEHAfterPal);

                        b.EmitFunc(OpLabel, lEHAfterPal);
                        b.EmitFunc(OpBranch, lEHAfterMode);

                        b.EmitFunc(OpLabel, lEHAfterMode);
                        uint highRes = b.NewId(); b.EmitFunc(OpLoad, tBool, highRes, vExtTmpOk);
                        b.EmitFunc(OpSelectionMerge, lEHNextInner, 0u);
                        b.EmitFunc(OpBranchConditional, highRes, lEHHit, lEHNextInner);

                        b.EmitFunc(OpLabel, lEHHit);
                        b.EmitFunc(OpStore, vMatched, cTrue);
                        b.EmitFunc(OpBranch, lEHExit);

                        b.EmitFunc(OpLabel, lEHNextInner);
                        b.EmitFunc(OpBranch, lEHNext);

                        b.EmitFunc(OpLabel, lEHNext);
                        b.EmitFunc(OpBranch, lEHCont);

                        b.EmitFunc(OpLabel, lEHCont);
                        b.EmitFunc(OpStore, vRuleIdx, IAdd(rEH, c1));
                        b.EmitFunc(OpBranch, lEHHdr);

                        b.EmitFunc(OpLabel, lEHExit);
                        b.EmitFunc(OpBranch, lELHighDone);

                        b.EmitFunc(OpLabel, lELHighDone);
                        b.EmitFunc(OpBranch, lAfterMultiKind);
                    }

                    b.EmitFunc(OpLabel, lStdPath);
                    b.EmitFunc(OpStore, vBroadOk, cFalse);
                    b.EmitFunc(OpStore, vNarrowOk, cFalse);

                    // Slice 1: Broad Low Rules [pureHighEnd .. broadEnd) with 16-bit nibble-7 register filter
                    uint lSlice1 = b.NewId(), lAfterSlice1 = b.NewId();
                    b.EmitFunc(OpSelectionMerge, lAfterSlice1, 0u);
                    b.EmitFunc(OpBranchConditional, hasBroadBool, lSlice1, lAfterSlice1);

                    b.EmitFunc(OpLabel, lSlice1);
                    uint nib7 = Shr(h4Multi, c28);
                    uint broadBit = BinOp(OpINotEqual, tBool, BAnd(Shr(broadNibMask, nib7), c1), c0);
                    uint nib1Pass = BinOp(OpLogicalOr, tBool, LNot(useBroadNibBool), broadBit);
                    uint lBroadLoopInit = b.NewId(), lEndSlice1 = b.NewId();
                    b.EmitFunc(OpSelectionMerge, lEndSlice1, 0u);
                    b.EmitFunc(OpBranchConditional, nib1Pass, lBroadLoopInit, lEndSlice1);

                    b.EmitFunc(OpLabel, lBroadLoopInit);
                    b.EmitFunc(OpStore, vRuleIdx, pureHighEnd);
                    uint lBrHdr = b.NewId(), lBrBody = b.NewId(), lBrHit = b.NewId(), lBrNext = b.NewId(), lBrCont = b.NewId(), lBrExit = b.NewId();
                    b.EmitFunc(OpBranch, lBrHdr);
                    b.EmitFunc(OpLabel, lBrHdr);
                    uint rBr = b.NewId(); b.EmitFunc(OpLoad, tU32, rBr, vRuleIdx);
                    uint brLoopCond = BinOp(OpULessThan, tBool, rBr, broadEnd);
                    b.EmitFunc(OpLoopMerge, lBrExit, lBrCont, 0u);
                    b.EmitFunc(OpBranchConditional, brLoopCond, lBrBody, lBrExit);
                    b.EmitFunc(OpLabel, lBrBody);
                    uint pBrRule = b.NewId(); b.EmitFunc(OpAccessChain, tPtrUboUVec4, pBrRule, vUbo, c4, rBr);
                    uint brVec = b.NewId(); b.EmitFunc(OpLoad, tUVec4, brVec, pBrRule);
                    uint brEq = BinOp(OpIEqual, tBool, BAnd(h4Multi, Extract(brVec, 0u)), Extract(brVec, 1u));
                    b.EmitFunc(OpSelectionMerge, lBrNext, 0u);
                    b.EmitFunc(OpBranchConditional, brEq, lBrHit, lBrNext);
                    b.EmitFunc(OpLabel, lBrHit);
                    b.EmitFunc(OpStore, vBroadOk, cTrue);
                    b.EmitFunc(OpBranch, lBrExit);
                    b.EmitFunc(OpLabel, lBrNext);
                    b.EmitFunc(OpBranch, lBrCont);
                    b.EmitFunc(OpLabel, lBrCont);
                    b.EmitFunc(OpStore, vRuleIdx, IAdd(rBr, c1));
                    b.EmitFunc(OpBranch, lBrHdr);
                    b.EmitFunc(OpLabel, lBrExit);
                    b.EmitFunc(OpBranch, lEndSlice1);
                    b.EmitFunc(OpLabel, lEndSlice1);
                    b.EmitFunc(OpBranch, lAfterSlice1);
                    b.EmitFunc(OpLabel, lAfterSlice1);

                    // Slice 2: Narrow Low Rules [broadEnd .. ruleCount) with 1024-bit Bloom filter
                    uint lSlice2 = b.NewId(), lAfterSlice2 = b.NewId();
                    b.EmitFunc(OpSelectionMerge, lAfterSlice2, 0u);
                    b.EmitFunc(OpBranchConditional, hasNarrowBool, lSlice2, lAfterSlice2);

                    b.EmitFunc(OpLabel, lSlice2);
                    b.EmitFunc(OpStore, vCandOk, cTrue);
                    uint lBloomChk = b.NewId(), lAfterBloom = b.NewId();
                    b.EmitFunc(OpSelectionMerge, lAfterBloom, 0u);
                    b.EmitFunc(OpBranchConditional, useBloomBool, lBloomChk, lAfterBloom);

                    b.EmitFunc(OpLabel, lBloomChk);
                    uint bKey = BAnd(h4Multi, commonLowMask);
                    uint bh1 = Shr(IMul(bKey, Cu(PatternPlan.BloomHashMul1)), c22);
                    uint bh2 = Shr(IMul(bKey, Cu(PatternPlan.BloomHashMul2)), c22);
                    uint bloomPass = BinOp(OpINotEqual, tBool, BAnd(LoadBloomBit(bh1), LoadBloomBit(bh2)), c0);
                    b.EmitFunc(OpStore, vCandOk, bloomPass);
                    b.EmitFunc(OpBranch, lAfterBloom);

                    b.EmitFunc(OpLabel, lAfterBloom);
                    uint candOkVal = b.NewId(); b.EmitFunc(OpLoad, tBool, candOkVal, vCandOk);
                    uint lNarLoopInit = b.NewId(), lEndSlice2 = b.NewId();
                    b.EmitFunc(OpSelectionMerge, lEndSlice2, 0u);
                    b.EmitFunc(OpBranchConditional, candOkVal, lNarLoopInit, lEndSlice2);

                    b.EmitFunc(OpLabel, lNarLoopInit);
                    b.EmitFunc(OpStore, vRuleIdx, broadEnd);
                    uint lNrHdr = b.NewId(), lNrBody = b.NewId(), lNrHit = b.NewId(), lNrNext = b.NewId(), lNrCont = b.NewId(), lNrExit = b.NewId();
                    b.EmitFunc(OpBranch, lNrHdr);
                    b.EmitFunc(OpLabel, lNrHdr);
                    uint rNr = b.NewId(); b.EmitFunc(OpLoad, tU32, rNr, vRuleIdx);
                    uint nrLoopCond = BinOp(OpULessThan, tBool, rNr, ruleCount);
                    b.EmitFunc(OpLoopMerge, lNrExit, lNrCont, 0u);
                    b.EmitFunc(OpBranchConditional, nrLoopCond, lNrBody, lNrExit);
                    b.EmitFunc(OpLabel, lNrBody);
                    uint pNrRule = b.NewId(); b.EmitFunc(OpAccessChain, tPtrUboUVec4, pNrRule, vUbo, c4, rNr);
                    uint nrVec = b.NewId(); b.EmitFunc(OpLoad, tUVec4, nrVec, pNrRule);
                    uint nrEq = BinOp(OpIEqual, tBool, BAnd(h4Multi, Extract(nrVec, 0u)), Extract(nrVec, 1u));
                    b.EmitFunc(OpSelectionMerge, lNrNext, 0u);
                    b.EmitFunc(OpBranchConditional, nrEq, lNrHit, lNrNext);
                    b.EmitFunc(OpLabel, lNrHit);
                    b.EmitFunc(OpStore, vNarrowOk, cTrue);
                    b.EmitFunc(OpBranch, lNrExit);
                    b.EmitFunc(OpLabel, lNrNext);
                    b.EmitFunc(OpBranch, lNrCont);
                    b.EmitFunc(OpLabel, lNrCont);
                    b.EmitFunc(OpStore, vRuleIdx, IAdd(rNr, c1));
                    b.EmitFunc(OpBranch, lNrHdr);
                    b.EmitFunc(OpLabel, lNrExit);
                    b.EmitFunc(OpBranch, lEndSlice2);
                    b.EmitFunc(OpLabel, lEndSlice2);
                    b.EmitFunc(OpBranch, lAfterSlice2);
                    b.EmitFunc(OpLabel, lAfterSlice2);

                    // Round 76 evaluation ONLY if Slice 0 exists or Slice 1 / Slice 2 matched H4
                    uint broadOkVal = b.NewId(); b.EmitFunc(OpLoad, tBool, broadOkVal, vBroadOk);
                    uint narrowOkVal = b.NewId(); b.EmitFunc(OpLoad, tBool, narrowOkVal, vNarrowOk);
                    uint needHighMulti = BinOp(OpLogicalOr, tBool, hasPureHighBool, BinOp(OpLogicalOr, tBool, broadOkVal, narrowOkVal));
                    uint lHighMulti = b.NewId(), lEndMulti = b.NewId();
                    b.EmitFunc(OpSelectionMerge, lEndMulti, 0u);
                    b.EmitFunc(OpBranchConditional, needHighMulti, lHighMulti, lEndMulti);

                    b.EmitFunc(OpLabel, lHighMulti);
                    uint a77MultiNk = ComputeA77NkForLane(lane, a76Multi);
                    uint h3Multi = IAdd(Rotl(IAdd(a77MultiNk, kv), 30), Cu(0x10325476u));

                    void EmitFullRangeCheck(uint startIdx, uint endIdx, bool checkLowToo)
                    {
                        b.EmitFunc(OpStore, vRuleIdx, startIdx);
                        uint lFHdr = b.NewId(), lFBody = b.NewId(), lFHit = b.NewId(), lFNext = b.NewId(), lFCont = b.NewId(), lFExit = b.NewId();
                        b.EmitFunc(OpBranch, lFHdr);
                        b.EmitFunc(OpLabel, lFHdr);
                        uint rF = b.NewId(); b.EmitFunc(OpLoad, tU32, rF, vRuleIdx);
                        uint fLoopCond = BinOp(OpULessThan, tBool, rF, endIdx);
                        b.EmitFunc(OpLoopMerge, lFExit, lFCont, 0u);
                        b.EmitFunc(OpBranchConditional, fLoopCond, lFBody, lFExit);
                        b.EmitFunc(OpLabel, lFBody);
                        uint pFRule = b.NewId(); b.EmitFunc(OpAccessChain, tPtrUboUVec4, pFRule, vUbo, c4, rF);
                        uint fVec = b.NewId(); b.EmitFunc(OpLoad, tUVec4, fVec, pFRule);
                        uint eqH = BinOp(OpIEqual, tBool, BAnd(h3Multi, Extract(fVec, 2u)), Extract(fVec, 3u));
                        uint fullEq = checkLowToo
                            ? BinOp(OpLogicalAnd, tBool, BinOp(OpIEqual, tBool, BAnd(h4Multi, Extract(fVec, 0u)), Extract(fVec, 1u)), eqH)
                            : eqH;
                        b.EmitFunc(OpSelectionMerge, lFNext, 0u);
                        b.EmitFunc(OpBranchConditional, fullEq, lFHit, lFNext);
                        b.EmitFunc(OpLabel, lFHit);
                        b.EmitFunc(OpStore, vMatched, cTrue);
                        b.EmitFunc(OpBranch, lFExit);
                        b.EmitFunc(OpLabel, lFNext);
                        b.EmitFunc(OpBranch, lFCont);
                        b.EmitFunc(OpLabel, lFCont);
                        b.EmitFunc(OpStore, vRuleIdx, IAdd(rF, c1));
                        b.EmitFunc(OpBranch, lFHdr);
                        b.EmitFunc(OpLabel, lFExit);
                    }

                    // Slice 0 High Check (gated by 16-bit pureHighNibMask on h3 >> 28)
                    uint nib15 = Shr(h3Multi, c28);
                    uint pureNibBit = BinOp(OpINotEqual, tBool, BAnd(Shr(pureHighNibMask, nib15), c1), c0);
                    uint s0Gate = BinOp(OpLogicalAnd, tBool, hasPureHighBool, BinOp(OpLogicalOr, tBool, LNot(usePureHighNibBool), pureNibBit));
                    uint lChkS0 = b.NewId(), lAfterChkS0 = b.NewId();
                    b.EmitFunc(OpSelectionMerge, lAfterChkS0, 0u);
                    b.EmitFunc(OpBranchConditional, s0Gate, lChkS0, lAfterChkS0);
                    b.EmitFunc(OpLabel, lChkS0);
                    EmitFullRangeCheck(c0, pureHighEnd, checkLowToo: false);
                    b.EmitFunc(OpBranch, lAfterChkS0);
                    b.EmitFunc(OpLabel, lAfterChkS0);

                    // Slice 1 High Check
                    uint curM1 = b.NewId(); b.EmitFunc(OpLoad, tBool, curM1, vMatched);
                    uint s1Gate = BinOp(OpLogicalAnd, tBool, LNot(curM1), broadOkVal);
                    uint lChkS1 = b.NewId(), lAfterChkS1 = b.NewId();
                    b.EmitFunc(OpSelectionMerge, lAfterChkS1, 0u);
                    b.EmitFunc(OpBranchConditional, s1Gate, lChkS1, lAfterChkS1);
                    b.EmitFunc(OpLabel, lChkS1);
                    EmitFullRangeCheck(pureHighEnd, broadEnd, checkLowToo: true);
                    b.EmitFunc(OpBranch, lAfterChkS1);
                    b.EmitFunc(OpLabel, lAfterChkS1);

                    // Slice 2 High Check
                    uint curM2 = b.NewId(); b.EmitFunc(OpLoad, tBool, curM2, vMatched);
                    uint s2Gate = BinOp(OpLogicalAnd, tBool, LNot(curM2), narrowOkVal);
                    uint lChkS2 = b.NewId(), lAfterChkS2 = b.NewId();
                    b.EmitFunc(OpSelectionMerge, lAfterChkS2, 0u);
                    b.EmitFunc(OpBranchConditional, s2Gate, lChkS2, lAfterChkS2);
                    b.EmitFunc(OpLabel, lChkS2);
                    EmitFullRangeCheck(broadEnd, ruleCount, checkLowToo: true);
                    b.EmitFunc(OpBranch, lAfterChkS2);
                    b.EmitFunc(OpLabel, lAfterChkS2);

                    b.EmitFunc(OpBranch, lEndMulti);
                    b.EmitFunc(OpLabel, lEndMulti);
                    b.EmitFunc(OpBranch, lAfterMultiKind);

                    b.EmitFunc(OpLabel, lAfterMultiKind);
                    b.EmitFunc(OpBranch, lAfterMatch);

                    b.EmitFunc(OpLabel, lAfterMatch);
                    uint didMatch = b.NewId(); b.EmitFunc(OpLoad, tBool, didMatch, vMatched);
                    uint lStoreM = b.NewId(), lAfterLaneM = b.NewId();
                    b.EmitFunc(OpSelectionMerge, lAfterLaneM, 0u);
                    b.EmitFunc(OpBranchConditional, didMatch, lStoreM, lAfterLaneM);
                    b.EmitFunc(OpLabel, lStoreM);
                    EmitAtomicStore(lane);
                    b.EmitFunc(OpBranch, lAfterLaneM);
                    b.EmitFunc(OpLabel, lAfterLaneM);
                }
                continue;
            }

            for (int lane = 0; lane < 4; lane++)
            {
                uint mixVal = MixOp(phase, lb[lane], lc[lane], ld[lane]);
                uint em = enableNvidiaImadOffload ? IAdd(IMul(le[lane], vOne), mixVal) : IAdd(le[lane], mixVal);
                uint t1 = IAdd(em, Rotl(la[lane], 5));
                uint bw = t is 14 or 15 ? Cu(templateFixed[t]) : wVecs[t][lane];
                uint wordVal = mask == 0u
                    ? bw
                    : (enableNvidiaImadOffload ? IAdd(IMul(BXor(bw, tw), vOne), kv) : IAdd(BXor(bw, tw), kv));
                uint nx = enableNvidiaImadOffload ? IAdd(IMul(t1, vOne), wordVal) : IAdd(t1, wordVal);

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

    private static byte[] BuildExtendedSpecializedSpirv(int workgroupSize, PatternPlan plan, bool enableNvidiaImadOffload = false)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(workgroupSize);

        uint[] templateFixed = Sha1ScheduleHelper.TemplateFixedSchedule;
        uint[] masks = Sha1ScheduleHelper.TimestampMasks;
        uint[] constants = Sha1ScheduleHelper.PhaseConstants;
        TimestampXorPlan xorPlan = Sha1ScheduleHelper.SharedXorPlan;

        KeyIdRule[] rules = plan.Rules;
        bool anyRuleNeedsH3 = rules.Any(static r => r.NeedsHighHalfCheck);
        bool anyRuleNeedsLowH4 = rules.Any(static r =>
            r.StructureMode != KeyIdStructureMode.None || r.MaskLow != 0u ||
            r.DecLowMask88 != 0u || r.AlphaLowMask88 != 0u || r.HasCustomLutLow);
        bool anyNeedsLowSwar = rules.Any(static r => r.DecLowMask88 != 0u || r.AlphaLowMask88 != 0u);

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

        for (uint i = 0; i <= 80u; i++) Cu(i);
        Cu(0x67452301u); Cu(0xEFCDAB89u); Cu(0x98BADCFEu); Cu(0x10325476u); Cu(0xC3D2E1F0u);
        Cu(0x000000FFu); Cu(0x0000FF00u); Cu(0x00FF0000u); Cu(0xFF000000u);
        Cu(0x0F0F0F0Fu); Cu(0xF0F0F0F0u); Cu(0xFFFFFFFFu);
        foreach (uint k in constants) Cu(k);
        foreach (uint tf in templateFixed) Cu(tf);
        foreach (KeyIdRule r in rules)
        {
            Cu(r.MaskLow); Cu(r.TargetLow); Cu(r.DecLowMask88); Cu(r.AlphaLowMask88);
            Cu(r.MaskHigh); Cu(r.TargetHigh); Cu(r.DecHighMask88); Cu(r.AlphaHighMask88);
            ReadOnlySpan<ushort> nibs = r.NibbleMasksSpan;
            for (int p = 0; p < 16; p++) Cu((uint)nibs[p]);
        }

        uint c0 = Cu(0u), c1 = Cu(1u), c2 = Cu(2u), c4 = Cu(4u), c8 = Cu(8u), c15 = Cu(15u), c24 = Cu(24u), c64 = Cu(64u), c77 = Cu(77u);

        uint tPtrInUVec3 = b.NewId(); b.EmitType(OpTypePointer, tPtrInUVec3, StorageClassInput, tUVec3);
        uint tPtrInU32 = b.NewId(); b.EmitType(OpTypePointer, tPtrInU32, StorageClassInput, tU32);
        uint vGid = b.NewId(); b.EmitGlobal(OpVariable, tPtrInUVec3, vGid, StorageClassInput);
        b.EmitDecoration(OpDecorate, vGid, DecorationBuiltIn, BuiltInGlobalInvocationId);

        uint tPcStruct = b.NewId();
        b.EmitType(OpTypeStruct, tPcStruct, tU32, tU32, tU32, tU32, tU32, tU32, tU32, tU32, tU32);
        b.EmitDecoration(OpDecorate, tPcStruct, DecorationBlock);
        for (uint m = 0; m < 9; m++) b.EmitDecoration(OpMemberDecorate, tPcStruct, m, DecorationOffset, m * 4u);
        uint tPtrPcStruct = b.NewId(); b.EmitType(OpTypePointer, tPtrPcStruct, StorageClassPushConstant, tPcStruct);
        uint tPtrPcU32 = b.NewId(); b.EmitType(OpTypePointer, tPtrPcU32, StorageClassPushConstant, tU32);
        uint vPc = b.NewId(); b.EmitGlobal(OpVariable, tPtrPcStruct, vPc, StorageClassPushConstant);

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

        uint BinOp(uint op, uint ty, uint x, uint y) { uint r = b.NewId(); b.EmitFunc(op, ty, r, x, y); return r; }
        uint IAdd(uint x, uint y) => BinOp(OpIAdd, tU32, x, y);
        uint IMul(uint x, uint y) => BinOp(OpIMul, tU32, x, y);
        uint BOr(uint x, uint y) => BinOp(OpBitwiseOr, tU32, x, y);
        uint BXor(uint x, uint y) => BinOp(OpBitwiseXor, tU32, x, y);
        uint BAnd(uint x, uint y) => BinOp(OpBitwiseAnd, tU32, x, y);
        uint Shl(uint x, uint y) => BinOp(OpShiftLeftLogical, tU32, x, y);
        uint Shr(uint x, uint y) => BinOp(OpShiftRightLogical, tU32, x, y);
        uint IEq(uint x, uint y) => BinOp(OpIEqual, tBool, x, y);
        uint INe(uint x, uint y) => BinOp(OpINotEqual, tBool, x, y);
        uint LOr(uint x, uint y) => BinOp(OpLogicalOr, tBool, x, y);
        uint LAnd(uint x, uint y) => BinOp(OpLogicalAnd, tBool, x, y);
        uint LNot(uint x) { uint r = b.NewId(); b.EmitFunc(OpLogicalNot, tBool, r, x); return r; }
        uint Rotl(uint x, int shift) => shift == 0 ? x : BOr(Shl(x, Cu((uint)shift)), Shr(x, Cu((uint)(32 - shift))));
        uint MixOp(int phase, uint rb, uint rc, uint rd) => phase switch
        {
            0 => BXor(rd, BAnd(rb, BXor(rc, rd))),
            2 => BXor(rb, BAnd(BXor(rb, rc), BXor(rb, rd))),
            _ => BXor(BXor(rb, rc), rd)
        };
        uint Extract(uint vec, uint comp) { uint ce = b.NewId(); b.EmitFunc(OpCompositeExtract, tU32, ce, vec, comp); return ce; }
        uint RevNibbles(uint v)
        {
            uint bs = BOr(
                BOr(Shl(BAnd(v, Cu(0x000000FFu)), c24), Shl(BAnd(v, Cu(0x0000FF00u)), c8)),
                BOr(Shr(BAnd(v, Cu(0x00FF0000u)), c8), Shr(BAnd(v, Cu(0xFF000000u)), c24)));
            return BOr(Shl(BAnd(bs, Cu(0x0F0F0F0Fu)), c4), Shr(BAnd(bs, Cu(0xF0F0F0F0u)), c4));
        }

        uint fnMain = b.NewId();
        uint lblEntry = b.NewId(), lblHdr = b.NewId(), lblBody = b.NewId(), lblCont = b.NewId(), lblExit = b.NewId();
        b.EmitFunc(OpFunction, tVoid, fnMain, 0u, tFn);
        b.EmitFunc(OpLabel, lblEntry);

        uint vOff = b.NewId(); b.EmitFunc(OpVariable, tPtrFnU32, vOff, StorageClassFunction);
        uint vIdx = b.NewId(); b.EmitFunc(OpVariable, tPtrFnU32, vIdx, StorageClassFunction);
        uint vMatched = b.NewId(); b.EmitFunc(OpVariable, tPtrFnBool, vMatched, StorageClassFunction);

        uint pGidX = b.NewId(); b.EmitFunc(OpAccessChain, tPtrInU32, pGidX, vGid, c0);
        uint gidX = b.NewId(); b.EmitFunc(OpLoad, tU32, gidX, pGidX);
        b.EmitFunc(OpStore, vOff, gidX);

        uint[] pc = new uint[9];
        foreach (uint i in new[] { 0u, 1u, 6u, 7u, 8u })
        {
            uint pp = b.NewId(); b.EmitFunc(OpAccessChain, tPtrPcU32, pp, vPc, Cu(i));
            uint pv = b.NewId(); b.EmitFunc(OpLoad, tU32, pv, pp);
            pc[i] = pv;
        }
        uint pFirst = pc[0], pCount = pc[1], pCap = pc[6], pStride = pc[7], pMode = pc[8];
        uint vOne = c1;
        if (enableNvidiaImadOffload)
        {
            uint isImpossible = IEq(pMode, Cu(0xFFFFFFFFu));
            vOne = b.NewId();
            b.EmitFunc(OpSelect, tU32, vOne, isImpossible, pFirst, c1);
        }

        var wVecs = new uint[Sha1ScheduleHelper.ScheduleRounds][];
        for (int t = 5; t < Sha1ScheduleHelper.ScheduleRounds; t++)
        {
            if (t is 14 or 15) continue;
            if (t == 76 && !anyRuleNeedsH3) continue;
            uint pw = b.NewId(); b.EmitFunc(OpAccessChain, tPtrUboUVec4, pw, vUbo, c0, Cu((uint)t));
            uint wv = b.NewId(); b.EmitFunc(OpLoad, tUVec4, wv, pw);
            wVecs[t] = [Extract(wv, 0u), Extract(wv, 1u), Extract(wv, 2u), Extract(wv, 3u)];
        }

        b.EmitFunc(OpBranch, lblHdr);
        b.EmitFunc(OpLabel, lblHdr);
        uint curOff = b.NewId(); b.EmitFunc(OpLoad, tU32, curOff, vOff);
        uint cond = BinOp(OpULessThan, tBool, curOff, pCount);
        b.EmitFunc(OpLoopMerge, lblExit, lblCont, 0u);
        b.EmitFunc(OpBranchConditional, cond, lblBody, lblExit);

        b.EmitFunc(OpLabel, lblBody);
        uint ts = IAdd(pFirst, curOff);

        var twMap = new Dictionary<uint, uint> { [1u] = ts };
        var xorSteps = xorPlan.Steps.ToDictionary(step => step.ResultMask);
        uint GetTw(uint mask)
        {
            if (twMap.TryGetValue(mask, out uint ex)) return ex;
            uint computed = BitOperations.IsPow2(mask)
                ? Rotl(ts, BitOperations.TrailingZeroCount(mask))
                : BXor(GetTw(xorSteps[mask].LeftMask), GetTw(xorSteps[mask].RightMask));
            twMap[mask] = computed;
            return computed;
        }

        uint shA = Cu(0x67452301u), shB = Cu(0xEFCDAB89u), shC = Cu(0x98BADCFEu), shD = Cu(0x10325476u), shE = Cu(0xC3D2E1F0u);
        for (int t = 0; t < 5; t++)
        {
            uint w = t == 1 ? IAdd(ts, Cu(constants[0])) : Cu(templateFixed[t]);
            uint nx = IAdd(IAdd(shE, MixOp(0, shB, shC, shD)), IAdd(Rotl(shA, 5), w));
            shE = shD; shD = shC; shC = Rotl(shB, 30); shB = shA; shA = nx;
        }

        uint[] la = { shA, shA, shA, shA };
        uint[] lb = { shB, shB, shB, shB };
        uint[] lc = { shC, shC, shC, shC };
        uint[] ld = { shD, shD, shD, shD };
        uint[] le = { shE, shE, shE, shE };

        uint base5 = IAdd(IAdd(shE, MixOp(0, shB, shC, shD)), Rotl(shA, 5));
        uint c5 = Rotl(shB, 30);
        for (int lane = 0; lane < 4; lane++)
        {
            le[lane] = shD; ld[lane] = shC; lc[lane] = c5; lb[lane] = shA; la[lane] = IAdd(base5, wVecs[5][lane]);
        }

        uint base6 = IAdd(le[0], MixOp(0, lb[0], lc[0], ld[0]));
        uint c6 = Rotl(lb[0], 30);
        for (int lane = 0; lane < 4; lane++)
        {
            uint nx = IAdd(IAdd(base6, Rotl(la[lane], 5)), wVecs[6][lane]);
            le[lane] = ld[lane]; ld[lane] = lc[lane]; lc[lane] = c6; lb[lane] = la[lane]; la[lane] = nx;
        }

        void EmitAtomicStore(int laneIdx)
        {
            uint slot = IMul(Cu((uint)laneIdx), IAdd(pCap, c1));
            uint pCntPtr = b.NewId(); b.EmitFunc(OpAccessChain, tPtrSsboU32, pCntPtr, vSsbo, c0, slot);
            uint isFindOne = INe(pMode, c0);
            uint lCas = b.NewId(), lAdd = b.NewId(), lGotIdx = b.NewId();
            b.EmitFunc(OpSelectionMerge, lGotIdx, 0u);
            b.EmitFunc(OpBranchConditional, isFindOne, lCas, lAdd);

            b.EmitFunc(OpLabel, lCas);
            uint idxCas = b.NewId(); b.EmitFunc(OpAtomicCompareExchange, tU32, idxCas, pCntPtr, c1, c0, c0, c1, c0);
            b.EmitFunc(OpStore, vIdx, idxCas);
            b.EmitFunc(OpBranch, lGotIdx);

            b.EmitFunc(OpLabel, lAdd);
            uint idxAdd = b.NewId(); b.EmitFunc(OpAtomicIAdd, tU32, idxAdd, pCntPtr, c1, c0, c1);
            b.EmitFunc(OpStore, vIdx, idxAdd);
            b.EmitFunc(OpBranch, lGotIdx);

            b.EmitFunc(OpLabel, lGotIdx);
            uint gotIdx = b.NewId(); b.EmitFunc(OpLoad, tU32, gotIdx, vIdx);
            uint inCap = BinOp(OpULessThan, tBool, gotIdx, pCap);
            uint lWriteTs = b.NewId(), lDoneStore = b.NewId();
            b.EmitFunc(OpSelectionMerge, lDoneStore, 0u);
            b.EmitFunc(OpBranchConditional, inCap, lWriteTs, lDoneStore);

            b.EmitFunc(OpLabel, lWriteTs);
            uint outPos = IAdd(slot, IAdd(c1, gotIdx));
            uint pOutPtr = b.NewId(); b.EmitFunc(OpAccessChain, tPtrSsboU32, pOutPtr, vSsbo, c0, outPos);
            b.EmitFunc(OpStore, pOutPtr, ts);
            b.EmitFunc(OpBranch, lDoneStore);

            b.EmitFunc(OpLabel, lDoneStore);
        }

        uint EmitHalfPredicate(KeyIdRule r, uint wordVal, uint? ge10Val, bool isLow)
        {
            uint fixedMask = isLow ? r.MaskLow : r.MaskHigh;
            uint fixedTarget = isLow ? r.TargetLow : r.TargetHigh;
            uint dec88 = isLow ? r.DecLowMask88 : r.DecHighMask88;
            uint alpha88 = isLow ? r.AlphaLowMask88 : r.AlphaHighMask88;
            bool hasLut = isLow ? r.HasCustomLutLow : r.HasCustomLutHigh;

            uint? condAcc = null;
            void AndCond(uint nextCond) => condAcc = condAcc.HasValue ? LAnd(condAcc.Value, nextCond) : nextCond;

            if (fixedMask == 0xFFFFFFFFu)
            {
                AndCond(IEq(wordVal, Cu(fixedTarget)));
            }
            else if (fixedMask != 0u)
            {
                AndCond(IEq(BAnd(wordVal, Cu(fixedMask)), Cu(fixedTarget)));
            }

            if (dec88 != 0u)
            {
                AndCond(IEq(BAnd(ge10Val!.Value, Cu(dec88)), c0));
            }

            if (alpha88 != 0u)
            {
                AndCond(IEq(BAnd(ge10Val!.Value, Cu(alpha88)), Cu(alpha88)));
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
                    uint nibVal = shift == 0 ? BAnd(wordVal, c15) : BAnd(Shr(wordVal, Cu((uint)shift)), c15);
                    AndCond(INe(BAnd(Shr(Cu((uint)allowed), nibVal), c1), c0));
                }
            }

            return condAcc ?? 0u;
        }

        for (int t = 7; t < Sha1ScheduleHelper.ScheduleRounds - 1; t++)
        {
            uint mask = masks[t];
            int phase = t / 20;
            uint kv = Cu(constants[phase]);
            uint tw = mask == 0u ? c0 : GetTw(mask);

            if (t == 75)
            {
                uint tw76 = c0;
                if (anyRuleNeedsH3)
                {
                    uint rem76 = masks[76];
                    var parts = new List<uint>(4);
                    while (rem76 != 0u)
                    {
                        uint bit = rem76 & (~rem76 + 1u);
                        rem76 ^= bit;
                        parts.Add(GetTw(bit));
                    }
                    tw76 = parts[0];
                    for (int p = 1; p < parts.Count; p++) tw76 = BXor(tw76, parts[p]);
                }

                for (int lane = 0; lane < 4; lane++)
                {
                    uint t1 = IAdd(IAdd(le[lane], MixOp(3, lb[lane], lc[lane], ld[lane])), Rotl(la[lane], 5));
                    uint a76Nk = IAdd(t1, BXor(wVecs[75][lane], tw));
                    b.EmitFunc(OpStore, vMatched, cFalse);

                    uint a76 = (anyRuleNeedsLowH4 || anyRuleNeedsH3) ? IAdd(a76Nk, kv) : 0u;
                    uint h4 = anyRuleNeedsLowH4 ? IAdd(Rotl(a76, 30), Cu(0xC3D2E1F0u)) : 0u;
                    uint ge10Low = anyNeedsLowSwar ? BAnd(h4, BOr(Shl(h4, c1), Shl(h4, c2))) : 0u;

                    for (int ri = 0; ri < rules.Length; ri++)
                    {
                        KeyIdRule r = rules[ri];
                        uint lowPred = anyRuleNeedsLowH4 ? EmitHalfPredicate(r, h4, anyNeedsLowSwar ? ge10Low : null, isLow: true) : 0u;
                        bool hasLow = lowPred != 0u;

                        if (!r.NeedsHighHalfCheck)
                        {
                            if (ri == 0)
                            {
                                b.EmitFunc(OpStore, vMatched, hasLow ? lowPred : cTrue);
                            }
                            else
                            {
                                uint prevM = b.NewId(); b.EmitFunc(OpLoad, tBool, prevM, vMatched);
                                b.EmitFunc(OpStore, vMatched, hasLow ? LOr(prevM, lowPred) : cTrue);
                            }
                            continue;
                        }

                        uint enterCond = 0u;
                        if (ri > 0)
                        {
                            uint prevM = b.NewId(); b.EmitFunc(OpLoad, tBool, prevM, vMatched);
                            enterCond = hasLow ? LAnd(LNot(prevM), lowPred) : LNot(prevM);
                        }
                        else if (hasLow)
                        {
                            enterCond = lowPred;
                        }

                        void EmitRuleHighCheck()
                        {
                            uint c76 = Rotl(lb[lane], 30);
                            uint a77 = IAdd(IAdd(IAdd(ld[lane], MixOp(3, la[lane], c76, lc[lane])), Rotl(a76, 5)), IAdd(BXor(wVecs[76][lane], tw76), kv));
                            uint h3 = IAdd(Rotl(a77, 30), Cu(0x10325476u));

                            uint highPred;
                            if (r.StructureMode == KeyIdStructureMode.Twin)
                            {
                                highPred = IEq(h3, h4);
                            }
                            else if (r.StructureMode == KeyIdStructureMode.Palindrome)
                            {
                                highPred = IEq(h3, RevNibbles(h4));
                            }
                            else
                            {
                                uint? ge10H = (r.DecHighMask88 != 0u || r.AlphaHighMask88 != 0u)
                                    ? BAnd(h3, BOr(Shl(h3, c1), Shl(h3, c2)))
                                    : null;
                                highPred = EmitHalfPredicate(r, h3, ge10H, isLow: false);
                            }

                            b.EmitFunc(OpStore, vMatched, highPred);
                        }

                        if (enterCond != 0u)
                        {
                            uint lEnter = b.NewId(), lSkip = b.NewId();
                            b.EmitFunc(OpSelectionMerge, lSkip, 0u);
                            b.EmitFunc(OpBranchConditional, enterCond, lEnter, lSkip);
                            b.EmitFunc(OpLabel, lEnter);
                            EmitRuleHighCheck();
                            b.EmitFunc(OpBranch, lSkip);
                            b.EmitFunc(OpLabel, lSkip);
                        }
                        else
                        {
                            EmitRuleHighCheck();
                        }
                    }

                    uint didMatch = b.NewId(); b.EmitFunc(OpLoad, tBool, didMatch, vMatched);
                    uint lStoreM = b.NewId(), lAfterLaneM = b.NewId();
                    b.EmitFunc(OpSelectionMerge, lAfterLaneM, 0u);
                    b.EmitFunc(OpBranchConditional, didMatch, lStoreM, lAfterLaneM);
                    b.EmitFunc(OpLabel, lStoreM);
                    EmitAtomicStore(lane);
                    b.EmitFunc(OpBranch, lAfterLaneM);
                    b.EmitFunc(OpLabel, lAfterLaneM);
                }
                continue;
            }

            for (int lane = 0; lane < 4; lane++)
            {
                uint mixVal = MixOp(phase, lb[lane], lc[lane], ld[lane]);
                uint em = enableNvidiaImadOffload ? IAdd(IMul(le[lane], vOne), mixVal) : IAdd(le[lane], mixVal);
                uint t1 = IAdd(em, Rotl(la[lane], 5));
                uint bw = t is 14 or 15 ? Cu(templateFixed[t]) : wVecs[t][lane];
                uint wordVal = mask == 0u
                    ? bw
                    : (enableNvidiaImadOffload ? IAdd(IMul(BXor(bw, tw), vOne), kv) : IAdd(BXor(bw, tw), kv));
                uint nx = enableNvidiaImadOffload ? IAdd(IMul(t1, vOne), wordVal) : IAdd(t1, wordVal);

                le[lane] = ld[lane]; ld[lane] = lc[lane]; lc[lane] = Rotl(lb[lane], 30); lb[lane] = la[lane]; la[lane] = nx;
            }
        }

        b.EmitFunc(OpBranch, lblCont);
        b.EmitFunc(OpLabel, lblCont);
        b.EmitFunc(OpStore, vOff, IAdd(curOff, pStride));
        b.EmitFunc(OpBranch, lblHdr);

        b.EmitFunc(OpLabel, lblExit);
        b.EmitFunc(OpReturn);
        b.EmitFunc(OpFunctionEnd);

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
            var words = new List<uint>(32_000)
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
