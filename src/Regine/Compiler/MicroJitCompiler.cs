#if !NETSTANDARD2_0
using System.Buffers.Binary;
using System.Text;
using MicroJit.Ir;
using MicroJit.Runtime;
#endif
using Regine.Analysis;
using Regine.Bytecode;
using Regine.Simd;

namespace Regine.Compiler;

#if !NETSTANDARD2_0
/// <summary>
/// Immutable, atomically ref-counted bundle owning a native MicroJit <see cref="CompiledModule"/>
/// (x86-64 / ARM64 machine code + unmanaged constant data) for a single compiled Regine pattern.
/// </summary>
public sealed class CompiledMicroJitArtifact : IDisposable
{
    public const int ModeMatchOnce = 0;
    public const int ModeMatchSticky = 1;
    public const int ModeCountMatches = 2;

    public const long ResultNoMatch = -1L;
    public const long ResultBacktrackLimitExceeded = -2L;
    public const long ResultStackOverflow = -4L;

    public readonly CompiledModule Module;
    public readonly CompiledFunction ExecFn;
    public readonly int CaptureCount;
    public readonly int LoopRegCount;
    public readonly bool NeedsBacktrack;
    public readonly bool NeedsCapsForExecution;
    public readonly bool AllCapturesUnconditional;
    public readonly int MachineCodeBytes;

    // Owner refcount (module creator + cache slot(s)) for deterministic disposal on cache eviction
    // while CompiledModule itself ref-counts in-flight executions safely.
    private int _ownerRefs = 1;

    public CompiledMicroJitArtifact(
        CompiledModule module,
        CompiledFunction execFn,
        int captureCount,
        int loopRegCount,
        bool needsBacktrack,
        bool needsCapsForExecution,
        bool allCapturesUnconditional)
    {
        Module = module;
        ExecFn = execFn;
        CaptureCount = captureCount;
        LoopRegCount = loopRegCount;
        NeedsBacktrack = needsBacktrack;
        NeedsCapsForExecution = needsCapsForExecution;
        AllCapturesUnconditional = allCapturesUnconditional;
        MachineCodeBytes = module.MachineCodeBytes;
    }

    public bool IsDisposed => Module.IsDisposed;

    public bool NeedsScratchBufferForMatch(bool captureNeeded) =>
        NeedsBacktrack || LoopRegCount > 0 || (CaptureCount > 0 && (captureNeeded || NeedsCapsForExecution));

    public bool NeedsScratchBufferForCount =>
        NeedsBacktrack || LoopRegCount > 0 || (CaptureCount > 0 && NeedsCapsForExecution);

    internal bool TryAddOwner()
    {
        while (true)
        {
            int cur = Volatile.Read(ref _ownerRefs);
            if (cur <= 0) return false;
            if (Interlocked.CompareExchange(ref _ownerRefs, cur + 1, cur) == cur)
                return true;
        }
    }

    internal void ReleaseOwner()
    {
        if (Interlocked.Decrement(ref _ownerRefs) == 0)
            Module.Dispose();
    }

    public void Dispose() => ReleaseOwner();
}

/// <summary>
/// Compiles a Regine <see cref="BytecodeProgram"/> directly into verified MicroJit IR and native
/// x86-64 (AVX2/SSE2) or ARM64 machine code without <c>Reflection.Emit</c> (100% NativeAOT-compatible).
/// </summary>
public static class MicroJitCompiler
{
    private const int BtEntryStrideBytes = 12; // 3 ints per backtrack entry: [kindOrTarget, field1, field2]
    private const int BtKindUndoCapture = -1;
    private const int BtKindUndoLoopReg = -2;
    private const int MaxBytecodeLength = 4096;
    private const int MaxCaptureCount = 64;
    private const int MaxLoopRegCount = 32;

    public static bool IsSupported => JitCompiler.IsNativeJitSupported;

    /// <summary>
    /// Attempts to compile <paramref name="program"/> into a native MicroJit artifact.
    /// Returns <see langword="null"/> if native MicroJit is unavailable on this host or if the program
    /// uses an opcode, prefilter, or Unicode feature not supported by this backend.
    /// </summary>
    public static CompiledMicroJitArtifact? TryCompile(BytecodeProgram program, CodeArena? codeArena = null)
    {
        if (!IsSupported)
            return null;

        if (program.UnicodeMode)
            return null;

        if (program.Code.Length > MaxBytecodeLength
            || program.CaptureCount > MaxCaptureCount
            || program.LoopRegCount > MaxLoopRegCount)
        {
            return null;
        }

        if (!IsPrefilterSupported(program.Prefilter))
            return null;

        // Pre-validate every opcode, char class, and backref before building IR.
        int[] code = program.Code;
        var opOffsets = new List<int>(code.Length / 2 + 4);
        var ipToIndex = new Dictionary<int, int>(code.Length / 2 + 4);
        var jumpTargetIps = new HashSet<int>();
        bool needsBacktrack = false;
        bool hasBackwardJump = false;

        int scanIp = 0;
        while (scanIp < code.Length)
        {
            int curOpIp = scanIp;
            ipToIndex[curOpIp] = opOffsets.Count;
            opOffsets.Add(curOpIp);
            var op = (OpCode)code[scanIp++];

            switch (op)
            {
                case OpCode.Success:
                case OpCode.Fail:
                case OpCode.AssertStartOfInput:
                case OpCode.AssertEndOfInput:
                case OpCode.AssertStartOfLine:
                case OpCode.AssertEndOfLine:
                    break;

                case OpCode.Jump:
                {
                    int target = code[scanIp++];
                    jumpTargetIps.Add(target);
                    if (target <= curOpIp) hasBackwardJump = true;
                    break;
                }

                case OpCode.PushBacktrack:
                {
                    needsBacktrack = true;
                    int target = code[scanIp++];
                    jumpTargetIps.Add(target);
                    break;
                }

                case OpCode.MatchChar:
                case OpCode.MatchCharBackward:
                case OpCode.MatchLiteral:
                case OpCode.MatchLiteralBackward:
                case OpCode.MatchLiteralAsciiIC:
                case OpCode.MatchLiteralAsciiICBackward:
                case OpCode.SetCaptureRegister:
                case OpCode.SetLoopRegToPos:
                case OpCode.IncLoopReg:
                case OpCode.FailIfPosEqualsLoopReg:
                    scanIp += 1;
                    break;

                case OpCode.AssertWordBoundary:
                case OpCode.AssertNonWordBoundary:
                    if (code[scanIp] != 0)
                        return null; // Unicode ignore-case \b/\B not handled in BMP MicroJit backend
                    scanIp += 1;
                    break;

                case OpCode.MatchCharClass:
                case OpCode.MatchCharClassBackward:
                    if (!IsCharClassSupported(program.CharClasses[code[scanIp]]))
                        return null;
                    scanIp += 1;
                    break;

                case OpCode.AssertLookbehindChar:
                case OpCode.AssertLookbehindLiteral:
                case OpCode.AssertLookaheadChar:
                case OpCode.AssertLookaheadLiteral:
                case OpCode.ResetCaptureRange:
                case OpCode.SetLoopReg:
                    scanIp += 2;
                    break;

                case OpCode.JumpIfLoopRegLt:
                case OpCode.JumpIfLoopRegGe:
                {
                    int target = code[scanIp + 2];
                    jumpTargetIps.Add(target);
                    if (target <= curOpIp) hasBackwardJump = true;
                    scanIp += 3;
                    break;
                }

                case OpCode.CheckEmptyLoop:
                    scanIp += 3;
                    break;

                case OpCode.AtomicLoopCharClass:
                    if (!IsCharClassSupported(program.CharClasses[code[scanIp]]))
                        return null;
                    scanIp += 3;
                    break;

                case OpCode.GreedyLoopCharClass:
                case OpCode.LazyLoopCharClass:
                    if (!IsCharClassSupported(program.CharClasses[code[scanIp]]))
                        return null;
                    needsBacktrack = true;
                    jumpTargetIps.Add(code[scanIp + 3]);
                    scanIp += 4;
                    break;

                case OpCode.GreedyLoopUntilChar:
                case OpCode.LazyLoopUntilChar:
                    if (!IsCharClassSupported(program.CharClasses[code[scanIp]]))
                        return null;
                    needsBacktrack = true;
                    jumpTargetIps.Add(code[scanIp + 4]);
                    scanIp += 5;
                    break;

                case OpCode.DisjointAltLoop:
                    if (!IsCharClassSupported(program.CharClasses[code[scanIp]])
                        || !IsCharClassSupported(program.CharClasses[code[scanIp + 1]])
                        || !IsCharClassSupported(program.CharClasses[code[scanIp + 2]]))
                    {
                        return null;
                    }
                    scanIp += 5;
                    break;

                case OpCode.MatchBackRef:
                {
                    var br = program.BackRefs[code[scanIp]];
                    if (br.IgnoreCase || br.UnicodeMode || br.CaptureIndices.Length != 1)
                        return null;
                    scanIp += 2;
                    break;
                }

                default:
                    return null;
            }
        }

        bool needsCapsForExecution = program.BackRefs.Length > 0;
        int capRegsLen = (program.CaptureCount + 1) * 2;
        int capRegsBytes = program.CaptureCount > 0 ? capRegsLen * 4 : 0;
        int loopRegCount = program.LoopRegCount;
        int loopRegsBytes = loopRegCount * 4;

        var mb = new IrModuleBuilder();

        // Embed constant data for multi-char literals and char-class bitmaps/tables (lazily, deduplicated by index)
        var litDataIds = new DataId?[program.Literals.Length];
        DataId GetLiteralData(int litIdx)
        {
            if (litDataIds[litIdx].HasValue) return litDataIds[litIdx]!.Value;
            var id = mb.AddConstData(Encoding.Unicode.GetBytes(program.Literals[litIdx]));
            litDataIds[litIdx] = id;
            return id;
        }

        var ccBitmapIds = new DataId?[program.CharClasses.Length];
        var ccTableIds = new DataId?[program.CharClasses.Length];

        DataId GetCcBitmap(SimdScanners.CompiledCharClass cc, int idx)
        {
            if (idx >= 0 && ccBitmapIds[idx].HasValue) return ccBitmapIds[idx]!.Value;
            Span<byte> bmp = stackalloc byte[16];
            if (cc.IsAsciiOnly)
            {
                BinaryPrimitives.WriteUInt64LittleEndian(bmp[..8], cc.AsciiLo);
                BinaryPrimitives.WriteUInt64LittleEndian(bmp[8..], cc.AsciiHi);
            }
            else
            {
                var tbl = cc.GetAsciiLookupTable();
                bmp.Clear();
                for (int c = 0; c < 128; c++)
                {
                    if (tbl[c] != 0)
                        bmp[c >> 3] |= (byte)(1 << (c & 7));
                }
            }
            var id = mb.AddConstData(bmp);
            if (idx >= 0) ccBitmapIds[idx] = id;
            return id;
        }

        DataId GetCcTable(SimdScanners.CompiledCharClass cc, int idx)
        {
            if (idx >= 0 && ccTableIds[idx].HasValue) return ccTableIds[idx]!.Value;
            var id = mb.AddConstData(cc.GetAsciiLookupTable());
            if (idx >= 0) ccTableIds[idx] = id;
            return id;
        }

        DataId? prefilterLitId = null;
        if (!string.IsNullOrEmpty(program.Prefilter.Literal) && program.Prefilter.Literal.Length > 8)
            prefilterLitId = mb.AddConstData(Encoding.Unicode.GetBytes(program.Prefilter.Literal));
        DataId? prefilterCcBmpId = null;
        if (program.Prefilter.CharClass is { IsAsciiOnly: true } pcc
            && pcc.FastKind != SimdScanners.CharClassFastKind.SingleRange
            && pcc.FastKind != SimdScanners.CharClassFastKind.SingleChar)
        {
            prefilterCcBmpId = GetCcBitmap(pcc, -1);
        }
        else if (program.Prefilter.Kind == PrefilterKind.LeadingLiteralIgnoreCase
            && program.Prefilter.IgnoreCaseLiteral is { PureAscii: { Length: > 0 } icPre } uicPre)
        {
            int anchorOff = uicPre.AnchorAOff;
            if (icPre.Mask[anchorOff] != 0)
            {
                Span<byte> icBmp = stackalloc byte[16];
                icBmp.Clear();
                int loC = icPre.Lowered[anchorOff];
                int hiC = loC & ~0x20;
                icBmp[loC >> 3] |= (byte)(1 << (loC & 7));
                icBmp[hiC >> 3] |= (byte)(1 << (hiC & 7));
                prefilterCcBmpId = mb.AddConstData(icBmp);
            }
        }
        DataId? prefixLoopTableId = null;
        if (program.Prefilter.PrefixLoopClass is { IsAsciiOnly: true } plcc)
            prefixLoopTableId = GetCcTable(plcc, -1);

        // Single unified entry point handles:
        //   modeFlags = 0 (MatchOnce non-sticky), 1 (MatchSticky), 2 (CountMatches global)
        // Parameters:
        //   arg0: startIndex (I32)
        //   arg1: modeFlags (I32)
        //   arg2: backtrackBudget (I32, 0 = unlimited)
        //   arg3: writeCaps (I32, 0 or 1; when 1 and CaptureCount > 0, buf1[0..capRegsBytes) holds captures)
        // Buffer layout (buf0 = ReadOnlySpan<char> text, buf1 = writable scratch int[] / char[]):
        //   [0 .. capOff)                       : capture registers (0 bytes if CaptureCount == 0 or writeCaps == 0)
        //   [capOff .. capOff + loopRegsBytes)  : loop registers
        //   [btBase .. buf1.ByteLength)         : backtrack stack (12 bytes per entry)
        var fn = mb.DefineFunction("exec_regex", IrType.I64, IrType.I32, IrType.I32, IrType.I32, IrType.I32);
        var bufText = new BufferId(0);
        var bufScratch = new BufferId(1);

        var argStart = fn.ArgI32(0);
        var argMode = fn.ArgI32(1);
        var argBudget = fn.ArgI32(2);
        var argWriteCaps = fn.ArgI32(3);

        bool dynamicCapRegion = program.CaptureCount > 0 && !needsCapsForExecution;
        int constCapRegionBytes = needsCapsForExecution ? capRegsBytes : 0;
        int constLoopBase = constCapRegionBytes;
        int constBtBase = constCapRegionBytes + loopRegsBytes;
        bool alwaysHasScratch = needsBacktrack || loopRegCount > 0 || (program.CaptureCount > 0 && needsCapsForExecution);
        bool needsFailAdv = program.Prefilter.Kind == PrefilterKind.InnerLiteralWithPrefixClass
            && program.Prefilter.SkipPastInnerLiteralOnFail;

        // Hot locals (MicroJit pins the highest loop-depth-weighted locals into hardware registers on x64 & ARM64)
        var locPos = fn.DeclareLocalI32();        // Current cursor during match attempt
        var locSearchPos = fn.DeclareLocalI32();  // Next candidate search position
        var locCand = fn.DeclareLocalI32();       // Current candidate start position
        LocalI32? locFailAdv = needsFailAdv ? fn.DeclareLocalI32() : null;

        // Secondary locals
        var locCount = fn.DeclareLocalI32();      // Match count (ModeCountMatches)
        LocalI32 locBtTop = default;
        LocalI32? locBtBase = null;
        LocalI32 locBudget = default;
        LocalI32 locBtAux = default;
        LocalI32? locLoopBase = null;

        if (needsBacktrack)
        {
            locBtTop = fn.DeclareLocalI32();
            if (dynamicCapRegion)
                locBtBase = fn.DeclareLocalI32();
            locBudget = fn.DeclareLocalI32();
            locBtAux = fn.DeclareLocalI32();
        }
        if (loopRegCount > 0 && dynamicCapRegion)
        {
            locLoopBase = fn.DeclareLocalI32();
        }

        // Dominating entry block (before the first branch/label):
        // - BufLen(bufText) (and BufLen(bufScratch) when always bound) hoists MicroJit's immutable
        //   BufferCount existence checks across the entire function.
        // - Storing entry locals before the first branch lets MicroJit elide prologue zero-initialization.
        var textLen = fn.ShrU(fn.BufLen(bufText), fn.ConstI32(1));
        ValI32? entryScratchLen = alwaysHasScratch ? fn.BufLen(bufScratch) : null;
        // Derive btMaxTop = BufLen(bufScratch) - BtEntryStrideBytes so MicroJit 0.3.1's BufLen-k
        // bounds proof elides the upper-bound check in every EmitPushBt CheckBufWindow!
        ValI32? btMaxTop = needsBacktrack ? fn.Sub(entryScratchLen!.Value, fn.ConstI32(BtEntryStrideBytes)) : null;
        int minLen = program.MinMatchLength;

        fn.StoreLocal(locSearchPos, argStart);
        fn.StoreLocal(locCount, fn.ConstI32(0));

        if (needsBacktrack || loopRegCount > 0)
        {
            if (dynamicCapRegion)
            {
                var capRegionBytes = fn.Select(argWriteCaps, fn.ConstI32(capRegsBytes), fn.ConstI32(0));
                if (locLoopBase.HasValue)
                    fn.StoreLocal(locLoopBase.Value, capRegionBytes);
                if (locBtBase.HasValue)
                    fn.StoreLocal(locBtBase.Value, loopRegsBytes == 0 ? capRegionBytes : fn.Add(capRegionBytes, fn.ConstI32(loopRegsBytes)));
            }

            if (needsBacktrack)
            {
                fn.StoreLocal(locBudget, argBudget);
            }
        }

        var lblOuterLoop = fn.DefineLabel();
        var lblBodyEntry = fn.DefineLabel();
        var lblOuterDone = fn.DefineLabel();
        var lblMatchFailed = fn.DefineLabel();
        var lblBacktrackDispatch = fn.DefineLabel();
        var lblMatchSucceeded = fn.DefineLabel();
        var lblReturnBacktrackExceeded = fn.DefineLabel();
        var lblReturnStackOverflow = fn.DefineLabel();

        // Only create labels for actual bytecode jump targets (eliminates redundant register flushes)
        var ipLabels = new Dictionary<int, IrLabel>(jumpTargetIps.Count);
        foreach (int targetIp in jumpTargetIps)
        {
            if (ipToIndex.TryGetValue(targetIp, out int targetIdx) && !ipLabels.ContainsKey(targetIdx))
                ipLabels[targetIdx] = fn.DefineLabel();
        }

        var btTargets = new List<IrLabel>();
        int RegisterBtTarget(IrLabel lbl)
        {
            int existing = btTargets.IndexOf(lbl);
            if (existing >= 0) return existing;
            int id = btTargets.Count;
            btTargets.Add(lbl);
            return id;
        }

        // Guard invalid startIndex or insufficient remaining text
        fn.BranchIfTrue(fn.LtS(argStart, fn.ConstI32(0)), lblOuterDone);
        fn.BranchIfTrue(fn.GtS(fn.Add(argStart, fn.ConstI32(minLen)), textLen), lblOuterDone);

        ValI32 GetBtBase() => locBtBase.HasValue ? fn.LoadLocal(locBtBase.Value) : fn.ConstI32(constBtBase);

        ValI32 GetLoopRegOffset(int regIdx) => locLoopBase.HasValue
            ? fn.Add(fn.LoadLocal(locLoopBase.Value), fn.ConstI32(regIdx * 4))
            : fn.ConstI32(constLoopBase + regIdx * 4);

        // Helper to push a 3-int (12-byte) backtrack entry with overflow check
        void EmitPushBt(ValI32 kindOrTarget, ValI32 field1, ValI32 field2)
        {
            var top = fn.LoadLocal(locBtTop);
            fn.BranchIfTrue(fn.GtS(top, btMaxTop!.Value), lblReturnStackOverflow);
            var win = fn.CheckBufWindow(bufScratch, top, BtEntryStrideBytes, writable: true);
            fn.WindowStoreI32(win, 0, kindOrTarget);
            fn.WindowStoreI32(win, 4, field1);
            fn.WindowStoreI32(win, 8, field2);
            fn.StoreLocal(locBtTop, fn.Add(top, fn.ConstI32(BtEntryStrideBytes)));
        }

        void EmitSetCaptureReg(int regIdx, ValI32 newPos)
        {
            if (program.CaptureCount == 0) return;

            void EmitBody()
            {
                int byteOff = regIdx * 4;
                if (needsBacktrack)
                {
                    var oldVal = fn.BufLoadI32(bufScratch, fn.ConstI32(byteOff));
                    fn.If(fn.Ne(oldVal, newPos), () =>
                    {
                        fn.If(fn.GtS(fn.LoadLocal(locBtTop), GetBtBase()), () =>
                            EmitPushBt(fn.ConstI32(BtKindUndoCapture), fn.ConstI32(regIdx), oldVal));
                        fn.BufStoreI32(bufScratch, fn.ConstI32(byteOff), newPos);
                    });
                }
                else
                {
                    fn.BufStoreI32(bufScratch, fn.ConstI32(byteOff), newPos);
                }
            }

            if (needsCapsForExecution)
                EmitBody();
            else
                fn.If(fn.Ne(argWriteCaps, fn.ConstI32(0)), EmitBody);
        }

        // Shared scratch locals for assertions / loops (keeps local count compact for register pinning)
        LocalI32? sharedPrevW = null;
        LocalI32? sharedNextW = null;
        LocalI32? sharedTmpA = null;
        LocalI32? sharedTmpB = null;
        LocalI32? sharedLoopStart = null;
        LocalI32? sharedSkipStart = null;
        LocalI32? sharedSkipLimit = null;

        // Sticky mode fast entry: skip prefilter and test only argStart
        fn.If(fn.Eq(argMode, fn.ConstI32(CompiledMicroJitArtifact.ModeMatchSticky)), () =>
        {
            fn.StoreLocal(locCand, argStart);
            fn.Jump(lblBodyEntry);
        });

        // --- Outer Search Loop ---
        fn.MarkLabel(lblOuterLoop);
        fn.BranchIfTrue(fn.GtS(fn.Add(fn.LoadLocal(locSearchPos), fn.ConstI32(minLen)), textLen), lblOuterDone);

        EmitPrefilter(fn, program.Prefilter, bufText, textLen, minLen,
            locSearchPos, locCand, locFailAdv, lblOuterDone,
            prefilterLitId, prefilterCcBmpId, prefixLoopTableId);

        // --- Candidate Match Entry ---
        fn.MarkLabel(lblBodyEntry);
        fn.StoreLocal(locPos, fn.LoadLocal(locCand));
        if (needsBacktrack)
        {
            fn.StoreLocal(locBtTop, GetBtBase());
            // In CountMatches mode, reset backtrack budget per candidate (matching BytecodeInterpreter.CountMatches)
            fn.If(fn.Eq(argMode, fn.ConstI32(CompiledMicroJitArtifact.ModeCountMatches)), () =>
                fn.StoreLocal(locBudget, argBudget));
        }

        // Reset capture registers [2 .. capRegsLen-1] to -1 unless all captures are written unconditionally
        if (program.CaptureCount > 0 && !program.AllCapturesUnconditional)
        {
            void EmitResetCaps()
            {
                int subCapCount = program.CaptureCount * 2;
                if (subCapCount <= 16)
                {
                    var win = fn.CheckBufWindow(bufScratch, fn.ConstI32(8), subCapCount * 4, writable: true);
                    for (int r = 0; r < subCapCount; r++)
                        fn.WindowStoreI32(win, r * 4, fn.ConstI32(-1));
                }
                else
                {
                    sharedTmpA ??= fn.DeclareLocalI32();
                    fn.StoreLocal(sharedTmpA.Value, fn.ConstI32(8));
                    var lblCapClr = fn.DefineLabel();
                    var lblCapClrDone = fn.DefineLabel();
                    fn.MarkLabel(lblCapClr);
                    var off = fn.LoadLocal(sharedTmpA.Value);
                    fn.BranchIfTrue(fn.GeS(off, fn.ConstI32(capRegsBytes)), lblCapClrDone);
                    fn.BufStoreI32(bufScratch, off, fn.ConstI32(-1));
                    fn.StoreLocal(sharedTmpA.Value, fn.Add(off, fn.ConstI32(4)));
                    fn.Jump(lblCapClr);
                    fn.MarkLabel(lblCapClrDone);
                }
            }

            if (needsCapsForExecution)
                EmitResetCaps();
            else
                fn.If(fn.Ne(argWriteCaps, fn.ConstI32(0)), EmitResetCaps);
        }

        var failLabel = needsBacktrack ? lblBacktrackDispatch : lblMatchFailed;

        // --- Emit Lowered Bytecode Body ---
        for (int idx = 0; idx < opOffsets.Count; idx++)
        {
            if (ipLabels.TryGetValue(idx, out var curLbl))
                fn.MarkLabel(curLbl);

            // Fuse straight-line fixed-width runs into ONE hoisted CheckBufWindow + unrolled WindowLoadU16/I32/I64
            int fusedEndIdx = TryEmitFusedFixedRun(
                fn, program, code, opOffsets, jumpTargetIps, idx,
                bufText, bufScratch, textLen, locPos, failLabel,
                argWriteCaps, needsBacktrack, needsCapsForExecution,
                GetCcTable, EmitSetCaptureReg);
            if (fusedEndIdx >= idx)
            {
                idx = fusedEndIdx;
                continue;
            }

            int ip = opOffsets[idx];
            var op = (OpCode)code[ip++];

            switch (op)
            {
                case OpCode.Success:
                    fn.Jump(lblMatchSucceeded);
                    break;

                case OpCode.Fail:
                    fn.Jump(failLabel);
                    break;

                case OpCode.Jump:
                {
                    int targetIp = code[ip];
                    if (hasBackwardJump && targetIp <= opOffsets[idx])
                        fn.CheckFuel(1);
                    fn.Jump(ipLabels[ipToIndex[targetIp]]);
                    break;
                }

                case OpCode.PushBacktrack:
                {
                    int targetBtIdx = RegisterBtTarget(ipLabels[ipToIndex[code[ip]]]);
                    EmitPushBt(fn.ConstI32(targetBtIdx), fn.LoadLocal(locPos), fn.ConstI32(0));
                    break;
                }

                case OpCode.MatchChar:
                {
                    int ch = code[ip];
                    var p = fn.LoadLocal(locPos);
                    fn.BranchIfTrue(fn.GeU(p, textLen), failLabel);
                    var c = fn.BufLoadU16(bufText, fn.Shl(p, fn.ConstI32(1)));
                    fn.BranchIfTrue(fn.Ne(c, fn.ConstI32(ch)), failLabel);
                    fn.StoreLocal(locPos, fn.Add(p, fn.ConstI32(1)));
                    break;
                }

                case OpCode.MatchCharBackward:
                {
                    int ch = code[ip];
                    var p = fn.LoadLocal(locPos);
                    fn.BranchIfTrue(fn.LeS(p, fn.ConstI32(0)), failLabel);
                    var prev = fn.Sub(p, fn.ConstI32(1));
                    var c = fn.BufLoadU16(bufText, fn.Shl(prev, fn.ConstI32(1)));
                    fn.BranchIfTrue(fn.Ne(c, fn.ConstI32(ch)), failLabel);
                    fn.StoreLocal(locPos, prev);
                    break;
                }

                case OpCode.MatchLiteral:
                {
                    int litIdx = code[ip];
                    string lit = program.Literals[litIdx];
                    var p = fn.LoadLocal(locPos);
                    if (lit.Length == 1)
                    {
                        fn.BranchIfTrue(fn.GeU(p, textLen), failLabel);
                        var c = fn.BufLoadU16(bufText, fn.Shl(p, fn.ConstI32(1)));
                        fn.BranchIfTrue(fn.Ne(c, fn.ConstI32(lit[0])), failLabel);
                    }
                    else if (lit.Length is > 1 and <= 8)
                    {
                        fn.BranchIfTrue(fn.GtS(p, fn.Sub(textLen, fn.ConstI32(lit.Length))), failLabel);
                        var win = fn.CheckBufWindow(bufText, fn.Shl(p, fn.ConstI32(1)), lit.Length * 2);
                        EmitWindowLiteralCheck(fn, win, 0, lit, failLabel);
                    }
                    else if (lit.Length > 8)
                    {
                        var ok = fn.MatchBytes(bufText, fn.Shl(p, fn.ConstI32(1)), GetLiteralData(litIdx), fn.ConstI32(0), fn.ConstI32(lit.Length * 2));
                        fn.BranchIfFalse(ok, failLabel);
                    }
                    fn.StoreLocal(locPos, fn.Add(p, fn.ConstI32(lit.Length)));
                    break;
                }

                case OpCode.MatchLiteralBackward:
                {
                    int litIdx = code[ip];
                    string lit = program.Literals[litIdx];
                    var p = fn.LoadLocal(locPos);
                    if (lit.Length > 0)
                    {
                        fn.BranchIfTrue(fn.LtS(p, fn.ConstI32(lit.Length)), failLabel);
                        var startP = fn.Sub(p, fn.ConstI32(lit.Length));
                        if (lit.Length <= 8)
                        {
                            var win = fn.CheckBufWindow(bufText, fn.Shl(startP, fn.ConstI32(1)), lit.Length * 2);
                            EmitWindowLiteralCheck(fn, win, 0, lit, failLabel);
                        }
                        else
                        {
                            var ok = fn.MatchBytes(bufText, fn.Shl(startP, fn.ConstI32(1)), GetLiteralData(litIdx), fn.ConstI32(0), fn.ConstI32(lit.Length * 2));
                            fn.BranchIfFalse(ok, failLabel);
                        }
                        fn.StoreLocal(locPos, startP);
                    }
                    break;
                }

                case OpCode.MatchLiteralAsciiIC:
                {
                    var ic = program.AsciiIcLiterals[code[ip]];
                    var p = fn.LoadLocal(locPos);
                    if (ic.Length > 0)
                    {
                        fn.BranchIfTrue(fn.GtS(p, fn.Sub(textLen, fn.ConstI32(ic.Length))), failLabel);
                        var win = fn.CheckBufWindow(bufText, fn.Shl(p, fn.ConstI32(1)), ic.Length * 2);
                        EmitWindowAsciiIcCheck(fn, win, 0, ic, failLabel);
                        fn.StoreLocal(locPos, fn.Add(p, fn.ConstI32(ic.Length)));
                    }
                    break;
                }

                case OpCode.MatchLiteralAsciiICBackward:
                {
                    var ic = program.AsciiIcLiterals[code[ip]];
                    var p = fn.LoadLocal(locPos);
                    if (ic.Length > 0)
                    {
                        fn.BranchIfTrue(fn.LtS(p, fn.ConstI32(ic.Length)), failLabel);
                        var startP = fn.Sub(p, fn.ConstI32(ic.Length));
                        var win = fn.CheckBufWindow(bufText, fn.Shl(startP, fn.ConstI32(1)), ic.Length * 2);
                        EmitWindowAsciiIcCheck(fn, win, 0, ic, failLabel);
                        fn.StoreLocal(locPos, startP);
                    }
                    break;
                }

                case OpCode.MatchCharClass:
                {
                    int ccIdx = code[ip];
                    var cc = program.CharClasses[ccIdx];
                    var p = fn.LoadLocal(locPos);
                    fn.BranchIfTrue(fn.GeU(p, textLen), failLabel);
                    var c = fn.BufLoadU16(bufText, fn.Shl(p, fn.ConstI32(1)));
                    EmitCharClassBranchIfNoMatch(fn, cc, ccIdx, c, failLabel, GetCcTable);
                    fn.StoreLocal(locPos, fn.Add(p, fn.ConstI32(1)));
                    break;
                }

                case OpCode.MatchCharClassBackward:
                {
                    int ccIdx = code[ip];
                    var cc = program.CharClasses[ccIdx];
                    var p = fn.LoadLocal(locPos);
                    fn.BranchIfTrue(fn.LeS(p, fn.ConstI32(0)), failLabel);
                    var prev = fn.Sub(p, fn.ConstI32(1));
                    var c = fn.BufLoadU16(bufText, fn.Shl(prev, fn.ConstI32(1)));
                    EmitCharClassBranchIfNoMatch(fn, cc, ccIdx, c, failLabel, GetCcTable);
                    fn.StoreLocal(locPos, prev);
                    break;
                }

                case OpCode.AtomicLoopCharClass:
                {
                    int ccIdx = code[ip];
                    int min = code[ip + 1];
                    int max = code[ip + 2];
                    var cc = program.CharClasses[ccIdx];
                    EmitSkipCharClassRun(fn, cc, ccIdx, bufText, textLen, locPos, min, max, failLabel, GetCcBitmap, GetCcTable, ref sharedSkipStart, ref sharedSkipLimit);
                    break;
                }

                case OpCode.GreedyLoopCharClass:
                {
                    int ccIdx = code[ip];
                    int min = code[ip + 1];
                    int max = code[ip + 2];
                    int afterIp = code[ip + 3];
                    var cc = program.CharClasses[ccIdx];
                    var afterLbl = ipLabels[ipToIndex[afterIp]];

                    sharedLoopStart ??= fn.DeclareLocalI32();
                    var locStart = sharedLoopStart.Value;
                    fn.StoreLocal(locStart, fn.LoadLocal(locPos));

                    EmitSkipCharClassRun(fn, cc, ccIdx, bufText, textLen, locPos, min, max, lblBacktrackDispatch, GetCcBitmap, GetCcTable, ref sharedSkipStart, ref sharedSkipLimit);

                    var matchEndP = fn.LoadLocal(locPos);
                    var minEnd = min == 0 ? fn.LoadLocal(locStart) : fn.Add(fn.LoadLocal(locStart), fn.ConstI32(min));

                    var lblResume = fn.DefineLabel();
                    int resumeBtIdx = RegisterBtTarget(lblResume);
                    fn.If(fn.GtS(matchEndP, minEnd), () =>
                        EmitPushBt(fn.ConstI32(resumeBtIdx), fn.Sub(matchEndP, fn.ConstI32(1)), minEnd));
                    fn.Jump(afterLbl);

                    fn.MarkLabel(lblResume);
                    var tryP = fn.LoadLocal(locPos);
                    var floorP = fn.LoadLocal(locBtAux);
                    fn.If(fn.GtS(tryP, floorP), () =>
                        EmitPushBt(fn.ConstI32(resumeBtIdx), fn.Sub(tryP, fn.ConstI32(1)), floorP));
                    fn.Jump(afterLbl);
                    break;
                }

                case OpCode.LazyLoopCharClass:
                {
                    int ccIdx = code[ip];
                    int min = code[ip + 1];
                    int max = code[ip + 2];
                    int afterIp = code[ip + 3];
                    var cc = program.CharClasses[ccIdx];
                    var afterLbl = ipLabels[ipToIndex[afterIp]];

                    sharedLoopStart ??= fn.DeclareLocalI32();
                    var locStart = sharedLoopStart.Value;
                    fn.StoreLocal(locStart, fn.LoadLocal(locPos));

                    EmitSkipCharClassRun(fn, cc, ccIdx, bufText, textLen, locPos, min, max, lblBacktrackDispatch, GetCcBitmap, GetCcTable, ref sharedSkipStart, ref sharedSkipLimit);

                    var maxEnd = fn.LoadLocal(locPos);
                    var minEnd = min == 0 ? fn.LoadLocal(locStart) : fn.Add(fn.LoadLocal(locStart), fn.ConstI32(min));
                    fn.StoreLocal(locPos, minEnd);

                    var lblResume = fn.DefineLabel();
                    int resumeBtIdx = RegisterBtTarget(lblResume);
                    fn.If(fn.GtS(maxEnd, minEnd), () =>
                        EmitPushBt(fn.ConstI32(resumeBtIdx), fn.Add(minEnd, fn.ConstI32(1)), maxEnd));
                    fn.Jump(afterLbl);

                    fn.MarkLabel(lblResume);
                    var tryP = fn.LoadLocal(locPos);
                    var ceilP = fn.LoadLocal(locBtAux);
                    fn.If(fn.LtS(tryP, ceilP), () =>
                        EmitPushBt(fn.ConstI32(resumeBtIdx), fn.Add(tryP, fn.ConstI32(1)), ceilP));
                    fn.Jump(afterLbl);
                    break;
                }

                case OpCode.GreedyLoopUntilChar:
                {
                    int ccIdx = code[ip];
                    int min = code[ip + 1];
                    int max = code[ip + 2];
                    int stopCh = code[ip + 3];
                    int afterIp = code[ip + 4];
                    var cc = program.CharClasses[ccIdx];
                    var afterLbl = ipLabels[ipToIndex[afterIp]];

                    sharedLoopStart ??= fn.DeclareLocalI32();
                    var locStart = sharedLoopStart.Value;
                    fn.StoreLocal(locStart, fn.LoadLocal(locPos));

                    EmitSkipCharClassRun(fn, cc, ccIdx, bufText, textLen, locPos, min, max, lblBacktrackDispatch, GetCcBitmap, GetCcTable, ref sharedSkipStart, ref sharedSkipLimit);

                    var maxEnd = fn.LoadLocal(locPos);
                    var minPos = min == 0 ? fn.LoadLocal(locStart) : fn.Add(fn.LoadLocal(locStart), fn.ConstI32(min));
                    sharedTmpA ??= fn.DeclareLocalI32();
                    sharedTmpB ??= fn.DeclareLocalI32();
                    var locScan = sharedTmpA.Value;
                    var locMin = sharedTmpB.Value;
                    fn.StoreLocal(locMin, minPos);

                    // maxIncl = min(maxEnd, textLen - 1)
                    fn.StoreLocal(locScan, fn.Select(fn.LtS(maxEnd, textLen), maxEnd, fn.Sub(textLen, fn.ConstI32(1))));

                    var lblScanBack = fn.DefineLabel();
                    var lblResume = fn.DefineLabel();
                    int resumeBtIdx = RegisterBtTarget(lblResume);

                    fn.MarkLabel(lblScanBack);
                    var curS = fn.LoadLocal(locScan);
                    var curMin = fn.LoadLocal(locMin);
                    fn.BranchIfTrue(fn.LtS(curS, curMin), lblBacktrackDispatch);
                    var sc = fn.BufLoadU16(bufText, fn.Shl(curS, fn.ConstI32(1)));
                    var lblHit = fn.DefineLabel();
                    fn.BranchIfTrue(fn.Eq(sc, fn.ConstI32(stopCh)), lblHit);
                    fn.StoreLocal(locScan, fn.Sub(curS, fn.ConstI32(1)));
                    fn.Jump(lblScanBack);

                    fn.MarkLabel(lblHit);
                    fn.StoreLocal(locPos, curS);
                    fn.If(fn.GtS(curS, curMin), () =>
                        EmitPushBt(fn.ConstI32(resumeBtIdx), fn.Sub(curS, fn.ConstI32(1)), curMin));
                    fn.Jump(afterLbl);

                    fn.MarkLabel(lblResume);
                    fn.StoreLocal(locScan, fn.LoadLocal(locPos));
                    fn.StoreLocal(locMin, fn.LoadLocal(locBtAux));
                    fn.Jump(lblScanBack);
                    break;
                }

                case OpCode.LazyLoopUntilChar:
                {
                    int ccIdx = code[ip];
                    int min = code[ip + 1];
                    int max = code[ip + 2];
                    int stopCh = code[ip + 3];
                    int afterIp = code[ip + 4];
                    var cc = program.CharClasses[ccIdx];
                    var afterLbl = ipLabels[ipToIndex[afterIp]];

                    sharedLoopStart ??= fn.DeclareLocalI32();
                    var locStart = sharedLoopStart.Value;
                    fn.StoreLocal(locStart, fn.LoadLocal(locPos));

                    EmitSkipCharClassRun(fn, cc, ccIdx, bufText, textLen, locPos, min, max, lblBacktrackDispatch, GetCcBitmap, GetCcTable, ref sharedSkipStart, ref sharedSkipLimit);

                    sharedTmpA ??= fn.DeclareLocalI32();
                    sharedTmpB ??= fn.DeclareLocalI32();
                    var locMaxEnd = sharedTmpA.Value;
                    var locScanFrom = sharedTmpB.Value;
                    fn.StoreLocal(locMaxEnd, fn.LoadLocal(locPos));
                    fn.StoreLocal(locScanFrom, min == 0 ? fn.LoadLocal(locStart) : fn.Add(fn.LoadLocal(locStart), fn.ConstI32(min)));

                    var lblFindStop = fn.DefineLabel();
                    var lblResume = fn.DefineLabel();
                    int resumeBtIdx = RegisterBtTarget(lblResume);

                    fn.MarkLabel(lblFindStop);
                    var hit = fn.FindCharU16(bufText, fn.LoadLocal(locScanFrom), fn.ConstI32(stopCh));
                    var curMax = fn.LoadLocal(locMaxEnd);
                    fn.BranchIfTrue(fn.LtS(hit, fn.ConstI32(0)), lblBacktrackDispatch);
                    fn.BranchIfTrue(fn.GtS(hit, curMax), lblBacktrackDispatch);
                    fn.StoreLocal(locPos, hit);
                    fn.If(fn.LtS(hit, curMax), () =>
                        EmitPushBt(fn.ConstI32(resumeBtIdx), fn.Add(hit, fn.ConstI32(1)), curMax));
                    fn.Jump(afterLbl);

                    fn.MarkLabel(lblResume);
                    fn.StoreLocal(locScanFrom, fn.LoadLocal(locPos));
                    fn.StoreLocal(locMaxEnd, fn.LoadLocal(locBtAux));
                    fn.Jump(lblFindStop);
                    break;
                }

                case OpCode.DisjointAltLoop:
                {
                    int cc0Idx = code[ip];
                    int b1FirstIdx = code[ip + 1];
                    int b1SecondIdx = code[ip + 2];
                    int min = code[ip + 3];
                    int capIndex = code[ip + 4];
                    var cc0 = program.CharClasses[cc0Idx];
                    var b1First = program.CharClasses[b1FirstIdx];
                    var b1Second = program.CharClasses[b1SecondIdx];

                    var cc0BmpId = GetCcBitmap(cc0, cc0Idx);

                    // If capturing and backtracking, save prior capture values once before loop (matching BytecodeInterpreter)
                    if (capIndex > 0 && needsBacktrack)
                    {
                        void SaveLoopCapUndo()
                        {
                            fn.If(fn.GtS(fn.LoadLocal(locBtTop), GetBtBase()), () =>
                            {
                                int r0 = capIndex * 2;
                                EmitPushBt(fn.ConstI32(BtKindUndoCapture), fn.ConstI32(r0), fn.BufLoadI32(bufScratch, fn.ConstI32(r0 * 4)));
                                EmitPushBt(fn.ConstI32(BtKindUndoCapture), fn.ConstI32(r0 + 1), fn.BufLoadI32(bufScratch, fn.ConstI32((r0 + 1) * 4)));
                            });
                        }
                        if (needsCapsForExecution) SaveLoopCapUndo();
                        else fn.If(fn.Ne(argWriteCaps, fn.ConstI32(0)), SaveLoopCapUndo);
                    }

                    LocalI32? locLoopStart = null;
                    if (min > 0)
                    {
                        sharedLoopStart ??= fn.DeclareLocalI32();
                        locLoopStart = sharedLoopStart.Value;
                        fn.StoreLocal(locLoopStart.Value, fn.LoadLocal(locPos));
                    }

                    var lblAltLoop = fn.DefineLabel();
                    var lblAltDone = fn.DefineLabel();
                    var lblTryEscape = fn.DefineLabel();

                    fn.MarkLabel(lblAltLoop);
                    var p = fn.LoadLocal(locPos);
                    var skipped = fn.SkipCharBitmapU16(bufText, p, cc0BmpId);
                    if (capIndex > 0)
                    {
                        void StoreRunCap()
                        {
                            fn.If(fn.GtS(skipped, p), () =>
                            {
                                int r0 = capIndex * 2;
                                fn.BufStoreI32(bufScratch, fn.ConstI32(r0 * 4), fn.Sub(skipped, fn.ConstI32(1)));
                                fn.BufStoreI32(bufScratch, fn.ConstI32((r0 + 1) * 4), skipped);
                            });
                        }
                        if (needsCapsForExecution) StoreRunCap();
                        else fn.If(fn.Ne(argWriteCaps, fn.ConstI32(0)), StoreRunCap);
                    }
                    fn.StoreLocal(locPos, skipped);
                    fn.BranchIfTrue(fn.GeU(skipped, textLen), lblAltDone);

                    if (!cc0.IsAsciiOnly)
                    {
                        var stopC = fn.BufLoadU16(bufText, fn.Shl(skipped, fn.ConstI32(1)));
                        fn.BranchIfTrue(fn.LtS(stopC, fn.ConstI32(128)), lblTryEscape);
                        EmitCharClassBranchIfNoMatch(fn, cc0, cc0Idx, stopC, lblTryEscape, GetCcTable);
                        var nextS = fn.Add(skipped, fn.ConstI32(1));
                        if (capIndex > 0)
                        {
                            void StoreNonAsciiCap()
                            {
                                int r0 = capIndex * 2;
                                fn.BufStoreI32(bufScratch, fn.ConstI32(r0 * 4), skipped);
                                fn.BufStoreI32(bufScratch, fn.ConstI32((r0 + 1) * 4), nextS);
                            }
                            if (needsCapsForExecution) StoreNonAsciiCap();
                            else fn.If(fn.Ne(argWriteCaps, fn.ConstI32(0)), StoreNonAsciiCap);
                        }
                        fn.StoreLocal(locPos, nextS);
                        fn.Jump(lblAltLoop);
                    }

                    fn.MarkLabel(lblTryEscape);
                    var p2 = fn.LoadLocal(locPos);
                    fn.BranchIfTrue(fn.GtS(p2, fn.Sub(textLen, fn.ConstI32(2))), lblAltDone);
                    var escWin = fn.CheckBufWindow(bufText, fn.Shl(p2, fn.ConstI32(1)), 4);
                    var c1 = fn.WindowLoadU16(escWin, 0);
                    EmitCharClassBranchIfNoMatch(fn, b1First, b1FirstIdx, c1, lblAltDone, GetCcTable);
                    var c2 = fn.WindowLoadU16(escWin, 2);
                    EmitCharClassBranchIfNoMatch(fn, b1Second, b1SecondIdx, c2, lblAltDone, GetCcTable);
                    var p2Next = fn.Add(p2, fn.ConstI32(2));
                    if (capIndex > 0)
                    {
                        void StoreEscCap()
                        {
                            int r0 = capIndex * 2;
                            fn.BufStoreI32(bufScratch, fn.ConstI32(r0 * 4), p2);
                            fn.BufStoreI32(bufScratch, fn.ConstI32((r0 + 1) * 4), p2Next);
                        }
                        if (needsCapsForExecution) StoreEscCap();
                        else fn.If(fn.Ne(argWriteCaps, fn.ConstI32(0)), StoreEscCap);
                    }
                    fn.StoreLocal(locPos, p2Next);
                    fn.Jump(lblAltLoop);

                    fn.MarkLabel(lblAltDone);
                    if (locLoopStart.HasValue)
                        fn.BranchIfTrue(fn.Eq(fn.LoadLocal(locPos), fn.LoadLocal(locLoopStart.Value)), failLabel);
                    break;
                }

                case OpCode.AssertStartOfInput:
                    fn.BranchIfTrue(fn.Ne(fn.LoadLocal(locPos), fn.ConstI32(0)), failLabel);
                    break;

                case OpCode.AssertEndOfInput:
                    fn.BranchIfTrue(fn.Ne(fn.LoadLocal(locPos), textLen), failLabel);
                    break;

                case OpCode.AssertStartOfLine:
                {
                    var p = fn.LoadLocal(locPos);
                    fn.If(fn.Ne(p, fn.ConstI32(0)), () =>
                    {
                        var prevC = fn.BufLoadU16(bufText, fn.Shl(fn.Sub(p, fn.ConstI32(1)), fn.ConstI32(1)));
                        EmitBranchIfNotLineTerminator(fn, prevC, failLabel);
                    });
                    break;
                }

                case OpCode.AssertEndOfLine:
                {
                    var p = fn.LoadLocal(locPos);
                    fn.If(fn.LtU(p, textLen), () =>
                    {
                        var curC = fn.BufLoadU16(bufText, fn.Shl(p, fn.ConstI32(1)));
                        EmitBranchIfNotLineTerminator(fn, curC, failLabel);
                    });
                    break;
                }

                case OpCode.AssertWordBoundary:
                case OpCode.AssertNonWordBoundary:
                {
                    var p = fn.LoadLocal(locPos);
                    sharedPrevW ??= fn.DeclareLocalI32();
                    sharedNextW ??= fn.DeclareLocalI32();
                    var prevW = sharedPrevW.Value;
                    var nextW = sharedNextW.Value;
                    fn.StoreLocal(prevW, fn.ConstI32(0));
                    fn.StoreLocal(nextW, fn.ConstI32(0));

                    fn.If(fn.GtS(p, fn.ConstI32(0)), () =>
                    {
                        var pc = fn.BufLoadU16(bufText, fn.Shl(fn.Sub(p, fn.ConstI32(1)), fn.ConstI32(1)));
                        fn.StoreLocal(prevW, EmitIsAsciiWord(fn, pc));
                    });
                    fn.If(fn.LtU(p, textLen), () =>
                    {
                        var nc = fn.BufLoadU16(bufText, fn.Shl(p, fn.ConstI32(1)));
                        fn.StoreLocal(nextW, EmitIsAsciiWord(fn, nc));
                    });

                    if (op == OpCode.AssertWordBoundary)
                        fn.BranchIfTrue(fn.Eq(fn.LoadLocal(prevW), fn.LoadLocal(nextW)), failLabel);
                    else
                        fn.BranchIfTrue(fn.Ne(fn.LoadLocal(prevW), fn.LoadLocal(nextW)), failLabel);
                    break;
                }

                case OpCode.AssertLookbehindChar:
                {
                    int ch = code[ip];
                    bool isPos = code[ip + 1] != 0;
                    var p = fn.LoadLocal(locPos);
                    if (isPos)
                    {
                        fn.BranchIfTrue(fn.LeS(p, fn.ConstI32(0)), failLabel);
                        var prevC = fn.BufLoadU16(bufText, fn.Shl(fn.Sub(p, fn.ConstI32(1)), fn.ConstI32(1)));
                        fn.BranchIfTrue(fn.Ne(prevC, fn.ConstI32(ch)), failLabel);
                    }
                    else
                    {
                        fn.If(fn.GtS(p, fn.ConstI32(0)), () =>
                        {
                            var prevC = fn.BufLoadU16(bufText, fn.Shl(fn.Sub(p, fn.ConstI32(1)), fn.ConstI32(1)));
                            fn.BranchIfTrue(fn.Eq(prevC, fn.ConstI32(ch)), failLabel);
                        });
                    }
                    break;
                }

                case OpCode.AssertLookbehindLiteral:
                {
                    int litIdx = code[ip];
                    bool isPos = code[ip + 1] != 0;
                    string lit = program.Literals[litIdx];
                    var p = fn.LoadLocal(locPos);
                    if (isPos)
                    {
                        fn.BranchIfTrue(fn.LtS(p, fn.ConstI32(lit.Length)), failLabel);
                        if (lit.Length > 0)
                        {
                            var startP = fn.Sub(p, fn.ConstI32(lit.Length));
                            if (lit.Length <= 8)
                            {
                                var win = fn.CheckBufWindow(bufText, fn.Shl(startP, fn.ConstI32(1)), lit.Length * 2);
                                EmitWindowLiteralCheck(fn, win, 0, lit, failLabel);
                            }
                            else
                            {
                                var ok = fn.MatchBytes(bufText, fn.Shl(startP, fn.ConstI32(1)), GetLiteralData(litIdx), fn.ConstI32(0), fn.ConstI32(lit.Length * 2));
                                fn.BranchIfFalse(ok, failLabel);
                            }
                        }
                    }
                    else
                    {
                        if (lit.Length == 0)
                        {
                            fn.Jump(failLabel);
                        }
                        else
                        {
                            fn.If(fn.GeS(p, fn.ConstI32(lit.Length)), () =>
                            {
                                var startP = fn.Sub(p, fn.ConstI32(lit.Length));
                                var lblNotEq = fn.DefineLabel();
                                if (lit.Length <= 8)
                                {
                                    var win = fn.CheckBufWindow(bufText, fn.Shl(startP, fn.ConstI32(1)), lit.Length * 2);
                                    EmitWindowLiteralCheck(fn, win, 0, lit, lblNotEq);
                                    fn.Jump(failLabel);
                                }
                                else
                                {
                                    var ok = fn.MatchBytes(bufText, fn.Shl(startP, fn.ConstI32(1)), GetLiteralData(litIdx), fn.ConstI32(0), fn.ConstI32(lit.Length * 2));
                                    fn.BranchIfTrue(ok, failLabel);
                                }
                                fn.MarkLabel(lblNotEq);
                            });
                        }
                    }
                    break;
                }

                case OpCode.AssertLookaheadChar:
                {
                    int ch = code[ip];
                    bool isPos = code[ip + 1] != 0;
                    var p = fn.LoadLocal(locPos);
                    if (isPos)
                    {
                        fn.BranchIfTrue(fn.GeU(p, textLen), failLabel);
                        var curC = fn.BufLoadU16(bufText, fn.Shl(p, fn.ConstI32(1)));
                        fn.BranchIfTrue(fn.Ne(curC, fn.ConstI32(ch)), failLabel);
                    }
                    else
                    {
                        fn.If(fn.LtU(p, textLen), () =>
                        {
                            var curC = fn.BufLoadU16(bufText, fn.Shl(p, fn.ConstI32(1)));
                            fn.BranchIfTrue(fn.Eq(curC, fn.ConstI32(ch)), failLabel);
                        });
                    }
                    break;
                }

                case OpCode.AssertLookaheadLiteral:
                {
                    int litIdx = code[ip];
                    bool isPos = code[ip + 1] != 0;
                    string lit = program.Literals[litIdx];
                    var p = fn.LoadLocal(locPos);
                    if (isPos)
                    {
                        if (lit.Length > 0)
                        {
                            fn.BranchIfTrue(fn.GtS(p, fn.Sub(textLen, fn.ConstI32(lit.Length))), failLabel);
                            if (lit.Length <= 8)
                            {
                                var win = fn.CheckBufWindow(bufText, fn.Shl(p, fn.ConstI32(1)), lit.Length * 2);
                                EmitWindowLiteralCheck(fn, win, 0, lit, failLabel);
                            }
                            else
                            {
                                var ok = fn.MatchBytes(bufText, fn.Shl(p, fn.ConstI32(1)), GetLiteralData(litIdx), fn.ConstI32(0), fn.ConstI32(lit.Length * 2));
                                fn.BranchIfFalse(ok, failLabel);
                            }
                        }
                    }
                    else
                    {
                        if (lit.Length == 0)
                        {
                            fn.Jump(failLabel);
                        }
                        else
                        {
                            fn.If(fn.LeS(p, fn.Sub(textLen, fn.ConstI32(lit.Length))), () =>
                            {
                                var lblNotEq = fn.DefineLabel();
                                if (lit.Length <= 8)
                                {
                                    var win = fn.CheckBufWindow(bufText, fn.Shl(p, fn.ConstI32(1)), lit.Length * 2);
                                    EmitWindowLiteralCheck(fn, win, 0, lit, lblNotEq);
                                    fn.Jump(failLabel);
                                }
                                else
                                {
                                    var ok = fn.MatchBytes(bufText, fn.Shl(p, fn.ConstI32(1)), GetLiteralData(litIdx), fn.ConstI32(0), fn.ConstI32(lit.Length * 2));
                                    fn.BranchIfTrue(ok, failLabel);
                                }
                                fn.MarkLabel(lblNotEq);
                            });
                        }
                    }
                    break;
                }

                case OpCode.SetCaptureRegister:
                {
                    int regIdx = code[ip];
                    EmitSetCaptureReg(regIdx, fn.LoadLocal(locPos));
                    break;
                }

                case OpCode.ResetCaptureRange:
                {
                    int startCap = code[ip];
                    int endCap = code[ip + 1];
                    int rStart = startCap * 2;
                    int rEnd = endCap * 2 + 1;
                    void EmitReset()
                    {
                        for (int r = rStart; r <= rEnd; r++)
                            EmitSetCaptureReg(r, fn.ConstI32(-1));
                    }
                    if (needsCapsForExecution) EmitReset();
                    else fn.If(fn.Ne(argWriteCaps, fn.ConstI32(0)), EmitReset);
                    break;
                }

                case OpCode.SetLoopReg:
                {
                    int regIdx = code[ip];
                    int val = code[ip + 1];
                    var off = GetLoopRegOffset(regIdx);
                    if (needsBacktrack)
                    {
                        var oldVal = fn.BufLoadI32(bufScratch, off);
                        fn.If(fn.Ne(oldVal, fn.ConstI32(val)), () =>
                        {
                            fn.If(fn.GtS(fn.LoadLocal(locBtTop), GetBtBase()), () =>
                                EmitPushBt(fn.ConstI32(BtKindUndoLoopReg), fn.ConstI32(regIdx), oldVal));
                            fn.BufStoreI32(bufScratch, off, fn.ConstI32(val));
                        });
                    }
                    else
                    {
                        fn.BufStoreI32(bufScratch, off, fn.ConstI32(val));
                    }
                    break;
                }

                case OpCode.SetLoopRegToPos:
                {
                    int regIdx = code[ip];
                    var off = GetLoopRegOffset(regIdx);
                    var p = fn.LoadLocal(locPos);
                    if (needsBacktrack)
                    {
                        var oldVal = fn.BufLoadI32(bufScratch, off);
                        fn.If(fn.Ne(oldVal, p), () =>
                        {
                            fn.If(fn.GtS(fn.LoadLocal(locBtTop), GetBtBase()), () =>
                                EmitPushBt(fn.ConstI32(BtKindUndoLoopReg), fn.ConstI32(regIdx), oldVal));
                            fn.BufStoreI32(bufScratch, off, p);
                        });
                    }
                    else
                    {
                        fn.BufStoreI32(bufScratch, off, p);
                    }
                    break;
                }

                case OpCode.IncLoopReg:
                {
                    int regIdx = code[ip];
                    var off = GetLoopRegOffset(regIdx);
                    var oldVal = fn.BufLoadI32(bufScratch, off);
                    if (needsBacktrack)
                    {
                        fn.If(fn.GtS(fn.LoadLocal(locBtTop), GetBtBase()), () =>
                            EmitPushBt(fn.ConstI32(BtKindUndoLoopReg), fn.ConstI32(regIdx), oldVal));
                    }
                    fn.BufStoreI32(bufScratch, off, fn.Add(oldVal, fn.ConstI32(1)));
                    break;
                }

                case OpCode.JumpIfLoopRegLt:
                {
                    int regIdx = code[ip];
                    int limit = code[ip + 1];
                    int targetIp = code[ip + 2];
                    if (hasBackwardJump && targetIp <= opOffsets[idx])
                        fn.CheckFuel(1);
                    var off = GetLoopRegOffset(regIdx);
                    fn.BranchIfTrue(fn.LtS(fn.BufLoadI32(bufScratch, off), fn.ConstI32(limit)), ipLabels[ipToIndex[targetIp]]);
                    break;
                }

                case OpCode.JumpIfLoopRegGe:
                {
                    int regIdx = code[ip];
                    int limit = code[ip + 1];
                    int targetIp = code[ip + 2];
                    if (hasBackwardJump && targetIp <= opOffsets[idx])
                        fn.CheckFuel(1);
                    var off = GetLoopRegOffset(regIdx);
                    fn.BranchIfTrue(fn.GeS(fn.BufLoadI32(bufScratch, off), fn.ConstI32(limit)), ipLabels[ipToIndex[targetIp]]);
                    break;
                }

                case OpCode.FailIfPosEqualsLoopReg:
                {
                    int regIdx = code[ip];
                    var off = GetLoopRegOffset(regIdx);
                    fn.BranchIfTrue(fn.Eq(fn.LoadLocal(locPos), fn.BufLoadI32(bufScratch, off)), failLabel);
                    break;
                }

                case OpCode.CheckEmptyLoop:
                {
                    int iterReg = code[ip];
                    int min = code[ip + 1];
                    int emptyPosReg = code[ip + 2];
                    var iterOff = GetLoopRegOffset(iterReg);
                    var posOff = GetLoopRegOffset(emptyPosReg);
                    fn.If(fn.GeS(fn.BufLoadI32(bufScratch, iterOff), fn.ConstI32(min)), () =>
                        fn.BranchIfTrue(fn.Eq(fn.LoadLocal(locPos), fn.BufLoadI32(bufScratch, posOff)), failLabel));
                    break;
                }

                case OpCode.MatchBackRef:
                {
                    var br = program.BackRefs[code[ip]];
                    int dir = code[ip + 1];
                    int capIdx = br.CaptureIndices[0];
                    var capWin = fn.CheckBufWindow(bufScratch, fn.ConstI32(capIdx * 8), 8);
                    var capStart = fn.WindowLoadI32(capWin, 0);
                    var capEnd = fn.WindowLoadI32(capWin, 4);

                    var lblBrDone = fn.DefineLabel();
                    fn.BranchIfTrue(fn.LtS(capStart, fn.ConstI32(0)), lblBrDone);
                    fn.BranchIfTrue(fn.LtS(capEnd, fn.ConstI32(0)), lblBrDone);
                    var capLen = fn.Sub(capEnd, capStart);
                    fn.BranchIfTrue(fn.LeS(capLen, fn.ConstI32(0)), lblBrDone);

                    sharedTmpA ??= fn.DeclareLocalI32();
                    sharedTmpB ??= fn.DeclareLocalI32();
                    var locMatchStart = sharedTmpA.Value;
                    var locK = sharedTmpB.Value;

                    var p = fn.LoadLocal(locPos);
                    if (dir > 0)
                    {
                        fn.BranchIfTrue(fn.GtS(fn.Add(p, capLen), textLen), failLabel);
                        fn.StoreLocal(locMatchStart, p);
                    }
                    else
                    {
                        fn.BranchIfTrue(fn.LtS(p, capLen), failLabel);
                        fn.StoreLocal(locMatchStart, fn.Sub(p, capLen));
                    }

                    fn.StoreLocal(locK, fn.ConstI32(0));
                    var lblBrLoop = fn.DefineLabel();
                    var lblBrLoopEnd = fn.DefineLabel();
                    fn.MarkLabel(lblBrLoop);
                    var k = fn.LoadLocal(locK);
                    fn.BranchIfTrue(fn.GeS(k, capLen), lblBrLoopEnd);
                    var cCap = fn.BufLoadU16(bufText, fn.Shl(fn.Add(capStart, k), fn.ConstI32(1)));
                    var cCur = fn.BufLoadU16(bufText, fn.Shl(fn.Add(fn.LoadLocal(locMatchStart), k), fn.ConstI32(1)));
                    fn.BranchIfTrue(fn.Ne(cCap, cCur), failLabel);
                    fn.StoreLocal(locK, fn.Add(k, fn.ConstI32(1)));
                    fn.Jump(lblBrLoop);

                    fn.MarkLabel(lblBrLoopEnd);
                    if (dir > 0)
                        fn.StoreLocal(locPos, fn.Add(p, capLen));
                    else
                        fn.StoreLocal(locPos, fn.LoadLocal(locMatchStart));
                    fn.MarkLabel(lblBrDone);
                    break;
                }
            }
        }

        // --- Backtrack Dispatcher ---
        fn.MarkLabel(lblBacktrackDispatch);
        if (needsBacktrack && btTargets.Count > 0)
        {
            var top = fn.LoadLocal(locBtTop);
            fn.BranchIfTrue(fn.LeS(top, GetBtBase()), lblMatchFailed);
            var newTop = fn.Sub(top, fn.ConstI32(BtEntryStrideBytes));
            fn.StoreLocal(locBtTop, newTop);

            var btWin = fn.CheckBufWindow(bufScratch, newTop, BtEntryStrideBytes);
            var kindOrTarget = fn.WindowLoadI32(btWin, 0);
            var field1 = fn.WindowLoadI32(btWin, 4);
            var field2 = fn.WindowLoadI32(btWin, 8);

            // Undo capture register (does not consume backtrack budget)
            if (program.CaptureCount > 0)
            {
                fn.If(fn.Eq(kindOrTarget, fn.ConstI32(BtKindUndoCapture)), () =>
                {
                    fn.BufStoreI32(bufScratch, fn.Shl(field1, fn.ConstI32(2)), field2);
                    fn.Jump(lblBacktrackDispatch);
                });
            }

            // Undo loop register (does not consume backtrack budget)
            if (loopRegCount > 0)
            {
                fn.If(fn.Eq(kindOrTarget, fn.ConstI32(BtKindUndoLoopReg)), () =>
                {
                    var scaledReg = fn.Shl(field1, fn.ConstI32(2));
                    var undoOff = locLoopBase.HasValue
                        ? fn.Add(fn.LoadLocal(locLoopBase.Value), scaledReg)
                        : (constLoopBase == 0 ? scaledReg : fn.Add(fn.ConstI32(constLoopBase), scaledReg));
                    fn.BufStoreI32(bufScratch, undoOff, field2);
                    fn.Jump(lblBacktrackDispatch);
                });
            }

            // Enforce backtrack budget (when argBudget > 0) for automatic O(n) ReDoS linear fallback!
            fn.If(fn.GtS(argBudget, fn.ConstI32(0)), () =>
            {
                var rem = fn.Sub(fn.LoadLocal(locBudget), fn.ConstI32(1));
                fn.StoreLocal(locBudget, rem);
                fn.BranchIfTrue(fn.LtS(rem, fn.ConstI32(0)), lblReturnBacktrackExceeded);
            });

            fn.CheckFuel(1);
            fn.StoreLocal(locPos, field1);
            fn.StoreLocal(locBtAux, field2);
            fn.Switch(kindOrTarget, lblMatchFailed, btTargets.ToArray());
        }
        else
        {
            fn.Jump(lblMatchFailed);
        }

        // --- Candidate Match Failed ---
        fn.MarkLabel(lblMatchFailed);
        if (program.Prefilter.Kind == PrefilterKind.StartAnchor)
        {
            fn.Jump(lblOuterDone);
        }
        else
        {
            fn.BranchIfTrue(fn.Eq(argMode, fn.ConstI32(CompiledMicroJitArtifact.ModeMatchSticky)), lblOuterDone);
            var cand = fn.LoadLocal(locCand);
            var nextCand = fn.Add(cand, fn.ConstI32(1));
            if (locFailAdv.HasValue)
            {
                var adv = fn.LoadLocal(locFailAdv.Value);
                fn.StoreLocal(locSearchPos, fn.Select(fn.GtS(adv, cand), adv, nextCand));
            }
            else
            {
                fn.StoreLocal(locSearchPos, nextCand);
            }
            fn.Jump(lblOuterLoop);
        }

        // --- Candidate Match Succeeded ---
        fn.MarkLabel(lblMatchSucceeded);
        var endP = fn.LoadLocal(locPos);
        var candP = fn.LoadLocal(locCand);

        // If single-match mode (0 or 1): return packed ((long)cand << 32) | (uint)endPos!
        var lblCountModeHit = fn.DefineLabel();
        fn.BranchIfTrue(fn.Eq(argMode, fn.ConstI32(CompiledMicroJitArtifact.ModeCountMatches)), lblCountModeHit);
        var packedStart = fn.Shl(fn.ToI64Unsigned(candP), fn.ConstI64(32));
        var packed = fn.Or(packedStart, fn.ToI64Unsigned(endP));
        fn.Return(packed);

        // Global CountMatches mode: increment count, advance searchPos, continue outer loop!
        fn.MarkLabel(lblCountModeHit);
        fn.StoreLocal(locCount, fn.Add(fn.LoadLocal(locCount), fn.ConstI32(1)));
        fn.StoreLocal(locSearchPos, fn.Select(fn.Eq(endP, candP), fn.Add(endP, fn.ConstI32(1)), endP));
        fn.Jump(lblOuterLoop);

        // --- Outer Done ---
        fn.MarkLabel(lblOuterDone);
        fn.Return(fn.Select(
            fn.Eq(argMode, fn.ConstI32(CompiledMicroJitArtifact.ModeCountMatches)),
            fn.ToI64(fn.LoadLocal(locCount)),
            fn.ConstI64(CompiledMicroJitArtifact.ResultNoMatch)));

        // --- Error / Fallback Returns ---
        fn.MarkLabel(lblReturnBacktrackExceeded);
        fn.Return(fn.ConstI64(CompiledMicroJitArtifact.ResultBacktrackLimitExceeded));

        fn.MarkLabel(lblReturnStackOverflow);
        fn.Return(fn.ConstI64(CompiledMicroJitArtifact.ResultStackOverflow));

        // JitCompiler.Compile unconditionally runs IrVerifier.Verify(irModule); avoid verifying twice!
        IrModule irModule = mb.Build(verify: false);
        // RetainIr = false releases the entire managed IR graph right after native machine code emission!
        var compiled = JitCompiler.Compile(
            irModule,
            helpers: null,
            new CompilationOptions
            {
                Backend = JitBackendKind.NativeJit,
                RetainIr = false,
                CodeArena = codeArena,
            });

        return new CompiledMicroJitArtifact(
            compiled,
            compiled.GetFunction(fn.FuncId),
            program.CaptureCount,
            program.LoopRegCount,
            needsBacktrack,
            needsCapsForExecution,
            program.AllCapturesUnconditional);
    }

    private static bool IsCharClassSupported(SimdScanners.CompiledCharClass cc)
    {
        if (cc.UnicodeMode) return false;
        if (cc.IsAsciiOnly) return true;
        if (cc.FastKind is SimdScanners.CharClassFastKind.Any
            or SimdScanners.CharClassFastKind.SingleChar
            or SimdScanners.CharClassFastKind.SingleRange
            or SimdScanners.CharClassFastKind.NegatedSingleChar
            or SimdScanners.CharClassFastKind.NegatedSingleRange)
        {
            return true;
        }
        if (cc.ComplementRanges is { Length: > 0 and <= 24 })
            return true;
        if (cc.Ranges is { Length: > 0 and <= 24 })
            return true;
        return false;
    }

    private static bool IsPrefilterSupported(Prefilter p) => p.Kind switch
    {
        PrefilterKind.None => true,
        PrefilterKind.StartAnchor => true,
        PrefilterKind.LeadingLiteral => !string.IsNullOrEmpty(p.Literal),
        PrefilterKind.LeadingLiteralIgnoreCase => p.IgnoreCaseLiteral?.PureAscii is { Length: > 0 },
        PrefilterKind.LeadingCharClass => p.CharClass is not null && p.CharClass.IsAsciiOnly && IsCharClassSupported(p.CharClass),
        PrefilterKind.FixedDistanceLiteral => p.IgnoreCaseLiteral is null && !string.IsNullOrEmpty(p.Literal),
        PrefilterKind.FixedDistanceCharClass => p.CharClass is not null && p.CharClass.IsAsciiOnly && IsCharClassSupported(p.CharClass),
        PrefilterKind.LookbehindLiteral => p.IgnoreCaseLiteral is null && !string.IsNullOrEmpty(p.Literal),
        PrefilterKind.InnerLiteralWithPrefixClass => p.IgnoreCaseLiteral is null
            && !string.IsNullOrEmpty(p.Literal)
            && p.PrefixLoopClass is { IsAsciiOnly: true }
            && p.PrefixLoopClass2 is null,
        PrefilterKind.BoundedInnerLiteral => p.IgnoreCaseLiteral is null
            && !string.IsNullOrEmpty(p.Literal)
            && p.FixedCodePointBack == 0
            && p.TrailingRequiredClass is null,
        _ => false,
    };

    private static void EmitPrefilter(
        IrFunctionBuilder fn,
        Prefilter pre,
        BufferId bufText,
        ValI32 textLen,
        int minLen,
        LocalI32 locSearchPos,
        LocalI32 locCand,
        LocalI32? locFailAdv,
        IrLabel lblDone,
        DataId? prefilterLitId,
        DataId? prefilterCcBmpId,
        DataId? prefixLoopTableId)
    {
        switch (pre.Kind)
        {
            case PrefilterKind.None:
                fn.StoreLocal(locCand, fn.LoadLocal(locSearchPos));
                break;

            case PrefilterKind.StartAnchor:
                fn.BranchIfTrue(fn.Ne(fn.LoadLocal(locSearchPos), fn.ConstI32(0)), lblDone);
                fn.StoreLocal(locCand, fn.ConstI32(0));
                break;

            case PrefilterKind.MultilineStartAnchor:
            {
                var sp = fn.LoadLocal(locSearchPos);
                var lblGot = fn.DefineLabel();
                fn.If(fn.Eq(sp, fn.ConstI32(0)), () =>
                {
                    fn.StoreLocal(locCand, fn.ConstI32(0));
                    fn.Jump(lblGot);
                });
                var prevC = fn.BufLoadU16(bufText, fn.Shl(fn.Sub(sp, fn.ConstI32(1)), fn.ConstI32(1)));
                var lblScanLt = fn.DefineLabel();
                EmitBranchIfNotLineTerminator(fn, prevC, lblScanLt);
                fn.StoreLocal(locCand, sp);
                fn.Jump(lblGot);

                fn.MarkLabel(lblScanLt);
                var locScan = fn.DeclareLocalI32();
                fn.StoreLocal(locScan, sp);
                var lblLtLoop = fn.DefineLabel();
                fn.MarkLabel(lblLtLoop);
                var cur = fn.LoadLocal(locScan);
                fn.BranchIfTrue(fn.GeU(cur, textLen), lblDone);
                var c = fn.BufLoadU16(bufText, fn.Shl(cur, fn.ConstI32(1)));
                var lblNext = fn.DefineLabel();
                EmitBranchIfNotLineTerminator(fn, c, lblNext);
                var nextPos = fn.Add(cur, fn.ConstI32(1));
                fn.BranchIfTrue(fn.GtS(fn.Add(nextPos, fn.ConstI32(minLen)), textLen), lblDone);
                fn.StoreLocal(locCand, nextPos);
                fn.Jump(lblGot);

                fn.MarkLabel(lblNext);
                fn.StoreLocal(locScan, fn.Add(cur, fn.ConstI32(1)));
                fn.Jump(lblLtLoop);

                fn.MarkLabel(lblGot);
                break;
            }

            case PrefilterKind.LeadingLiteral:
            {
                string lit = pre.Literal!;
                var found = fn.FindCharU16(bufText, fn.LoadLocal(locSearchPos), fn.ConstI32(lit[0]));
                fn.BranchIfTrue(fn.LtS(found, fn.ConstI32(0)), lblDone);
                fn.BranchIfTrue(fn.GtS(fn.Add(found, fn.ConstI32(minLen)), textLen), lblDone);
                fn.StoreLocal(locCand, found);
                break;
            }

            case PrefilterKind.LeadingLiteralIgnoreCase:
            {
                var uic = pre.IgnoreCaseLiteral!;
                var ic = uic.PureAscii!;
                int anchorOff = uic.AnchorAOff;
                var scanStart = anchorOff == 0 ? fn.LoadLocal(locSearchPos) : fn.Add(fn.LoadLocal(locSearchPos), fn.ConstI32(anchorOff));
                ValI32 found = ic.Mask[anchorOff] != 0
                    ? fn.FindCharBitmapU16(bufText, scanStart, prefilterCcBmpId!.Value)
                    : fn.FindCharU16(bufText, scanStart, fn.ConstI32(ic.Lowered[anchorOff]));
                fn.BranchIfTrue(fn.LtS(found, fn.ConstI32(0)), lblDone);
                var cand = anchorOff == 0 ? found : fn.Sub(found, fn.ConstI32(anchorOff));
                fn.BranchIfTrue(fn.GtS(fn.Add(cand, fn.ConstI32(minLen)), textLen), lblDone);
                fn.StoreLocal(locCand, cand);
                break;
            }

            case PrefilterKind.FixedDistanceLiteral:
            {
                string lit = pre.Literal!;
                int dist = pre.FixedOffset;
                var scanStart = fn.Add(fn.LoadLocal(locSearchPos), fn.ConstI32(dist));
                var found = fn.FindCharU16(bufText, scanStart, fn.ConstI32(lit[0]));
                fn.BranchIfTrue(fn.LtS(found, fn.ConstI32(0)), lblDone);
                var cand = fn.Sub(found, fn.ConstI32(dist));
                fn.BranchIfTrue(fn.GtS(fn.Add(cand, fn.ConstI32(minLen)), textLen), lblDone);
                fn.StoreLocal(locCand, cand);
                break;
            }

            case PrefilterKind.FixedDistanceCharClass:
            {
                var cc = pre.CharClass!;
                int dist = pre.FixedOffset;
                var scanStart = fn.Add(fn.LoadLocal(locSearchPos), fn.ConstI32(dist));
                ValI32 found = EmitFindAsciiCharClass(fn, cc, bufText, scanStart, prefilterCcBmpId);
                fn.BranchIfTrue(fn.LtS(found, fn.ConstI32(0)), lblDone);
                var cand = fn.Sub(found, fn.ConstI32(dist));
                fn.BranchIfTrue(fn.GtS(fn.Add(cand, fn.ConstI32(minLen)), textLen), lblDone);
                fn.StoreLocal(locCand, cand);
                break;
            }

            case PrefilterKind.LookbehindLiteral:
            {
                string lit = pre.Literal!;
                int litLen = lit.Length;
                var sp = fn.LoadLocal(locSearchPos);
                var initialScan = fn.Select(fn.GeS(sp, fn.ConstI32(litLen)), fn.Sub(sp, fn.ConstI32(litLen)), fn.ConstI32(0));

                if (litLen == 1)
                {
                    var found = fn.FindCharU16(bufText, initialScan, fn.ConstI32(lit[0]));
                    fn.BranchIfTrue(fn.LtS(found, fn.ConstI32(0)), lblDone);
                    var cand = fn.Add(found, fn.ConstI32(1));
                    fn.BranchIfTrue(fn.GtS(fn.Add(cand, fn.ConstI32(minLen)), textLen), lblDone);
                    fn.StoreLocal(locCand, cand);
                }
                else
                {
                    var scanFrom = fn.DeclareLocalI32();
                    fn.StoreLocal(scanFrom, initialScan);

                    var lblFindLb = fn.DefineLabel();
                    fn.MarkLabel(lblFindLb);
                    var found = fn.FindCharU16(bufText, fn.LoadLocal(scanFrom), fn.ConstI32(lit[0]));
                    fn.BranchIfTrue(fn.LtS(found, fn.ConstI32(0)), lblDone);
                    var cand = fn.Add(found, fn.ConstI32(litLen));
                    long lbReq = (long)litLen + minLen;
                    if (lbReq <= 0x3FFF_FFFF)
                        fn.BranchIfTrue(fn.GtS(found, fn.Sub(textLen, fn.ConstI32((int)lbReq))), lblDone);
                    else
                        fn.BranchIfTrue(fn.GtS(fn.Add(cand, fn.ConstI32(minLen)), textLen), lblDone);

                    var lblOk = fn.DefineLabel();
                    var lblMismatch = fn.DefineLabel();
                    if (litLen <= 8)
                    {
                        var win = fn.CheckBufWindow(bufText, fn.Shl(found, fn.ConstI32(1)), litLen * 2);
                        EmitWindowLiteralCheck(fn, win, 0, lit, lblMismatch);
                        fn.Jump(lblOk);
                    }
                    else
                    {
                        var ok = fn.MatchBytes(bufText, fn.Shl(found, fn.ConstI32(1)), prefilterLitId!.Value, fn.ConstI32(0), fn.ConstI32(litLen * 2));
                        fn.BranchIfTrue(ok, lblOk);
                    }
                    fn.MarkLabel(lblMismatch);
                    fn.StoreLocal(scanFrom, fn.Add(found, fn.ConstI32(1)));
                    fn.Jump(lblFindLb);
                    fn.MarkLabel(lblOk);
                    fn.StoreLocal(locCand, cand);
                }
                break;
            }

            case PrefilterKind.LeadingCharClass:
            {
                var cc = pre.CharClass!;
                var sp = fn.LoadLocal(locSearchPos);
                var lblGot = fn.DefineLabel();
                if (pre.AllowPositionZero)
                {
                    fn.If(fn.Eq(sp, fn.ConstI32(0)), () =>
                    {
                        fn.StoreLocal(locCand, fn.ConstI32(0));
                        fn.Jump(lblGot);
                    });
                }
                ValI32 found = EmitFindAsciiCharClass(fn, cc, bufText, sp, prefilterCcBmpId);
                fn.BranchIfTrue(fn.LtS(found, fn.ConstI32(0)), lblDone);
                fn.BranchIfTrue(fn.GtS(fn.Add(found, fn.ConstI32(minLen)), textLen), lblDone);
                fn.StoreLocal(locCand, found);
                fn.MarkLabel(lblGot);
                break;
            }

            case PrefilterKind.InnerLiteralWithPrefixClass:
            {
                string lit = pre.Literal!;
                int pMin = pre.PrefixLoopMin;
                int pMax = pre.PrefixLoopMax;
                var tblId = prefixLoopTableId!.Value;

                var locInnerScan = fn.DeclareLocalI32();
                fn.StoreLocal(locInnerScan, pMin == 0 ? fn.LoadLocal(locSearchPos) : fn.Add(fn.LoadLocal(locSearchPos), fn.ConstI32(pMin)));

                var lblFindInner = fn.DefineLabel();
                fn.MarkLabel(lblFindInner);

                var hit = fn.FindCharU16(bufText, fn.LoadLocal(locInnerScan), fn.ConstI32(lit[0]));
                fn.BranchIfTrue(fn.LtS(hit, fn.ConstI32(0)), lblDone);

                if (lit.Length > 1)
                {
                    var lblLitMatched = fn.DefineLabel();
                    var lblLitMismatch = fn.DefineLabel();
                    if (lit.Length <= 8)
                    {
                        fn.BranchIfTrue(fn.GtS(hit, fn.Sub(textLen, fn.ConstI32(lit.Length))), lblDone);
                        var litWin = fn.CheckBufWindow(bufText, fn.Shl(hit, fn.ConstI32(1)), lit.Length * 2);
                        EmitWindowLiteralCheck(fn, litWin, 0, lit, lblLitMismatch);
                        fn.Jump(lblLitMatched);
                    }
                    else
                    {
                        var litOk = fn.MatchBytes(bufText, fn.Shl(hit, fn.ConstI32(1)), prefilterLitId!.Value, fn.ConstI32(0), fn.ConstI32(lit.Length * 2));
                        fn.BranchIfTrue(litOk, lblLitMatched);
                    }
                    fn.MarkLabel(lblLitMismatch);
                    fn.StoreLocal(locInnerScan, fn.Add(hit, fn.ConstI32(1)));
                    fn.Jump(lblFindInner);
                    fn.MarkLabel(lblLitMatched);
                }

                if (pre.RequireTrailingAsciiNonWord)
                {
                    var afterLit = fn.Add(hit, fn.ConstI32(lit.Length));
                    fn.If(fn.LtU(afterLit, textLen), () =>
                    {
                        var ac = fn.BufLoadU16(bufText, fn.Shl(afterLit, fn.ConstI32(1)));
                        fn.If(EmitIsAsciiWord(fn, ac), () =>
                        {
                            fn.StoreLocal(locInnerScan, fn.Add(hit, fn.ConstI32(1)));
                            fn.Jump(lblFindInner);
                        });
                    });
                }

                // Walk backward over prefix class up to searchPos and pMax
                var locBack = fn.DeclareLocalI32();
                fn.StoreLocal(locBack, hit);
                LocalI32 locMinBackPos;
                if (pMax < int.MaxValue)
                {
                    locMinBackPos = fn.DeclareLocalI32();
                    var sp = fn.LoadLocal(locSearchPos);
                    var maxStart = fn.Sub(hit, fn.ConstI32(pMax));
                    fn.StoreLocal(locMinBackPos, fn.Select(fn.GtS(maxStart, sp), maxStart, sp));
                }
                else
                {
                    locMinBackPos = locSearchPos;
                }

                var lblWalkBack = fn.DefineLabel();
                var lblWalkDone = fn.DefineLabel();
                fn.MarkLabel(lblWalkBack);
                var curB = fn.LoadLocal(locBack);
                fn.BranchIfTrue(fn.LeS(curB, fn.LoadLocal(locMinBackPos)), lblWalkDone);
                var prevC = fn.BufLoadU16(bufText, fn.Shl(fn.Sub(curB, fn.ConstI32(1)), fn.ConstI32(1)));
                fn.BranchIfTrue(fn.GeS(prevC, fn.ConstI32(128)), lblWalkDone);
                fn.BranchIfFalse(fn.DataLoadU8(tblId, prevC), lblWalkDone);
                fn.StoreLocal(locBack, fn.Sub(curB, fn.ConstI32(1)));
                fn.Jump(lblWalkBack);

                fn.MarkLabel(lblWalkDone);
                var backLen = fn.Sub(hit, fn.LoadLocal(locBack));
                fn.If(fn.LtS(backLen, fn.ConstI32(pMin)), () =>
                {
                    fn.StoreLocal(locInnerScan, fn.Add(hit, fn.ConstI32(1)));
                    fn.Jump(lblFindInner);
                });

                var finalCand = fn.LoadLocal(locBack);
                fn.BranchIfTrue(fn.GtS(fn.Add(finalCand, fn.ConstI32(minLen)), textLen), lblDone);
                fn.StoreLocal(locCand, finalCand);
                if (locFailAdv.HasValue)
                    fn.StoreLocal(locFailAdv.Value, fn.Add(hit, fn.ConstI32(lit.Length)));
                break;
            }

            case PrefilterKind.BoundedInnerLiteral:
            {
                string lit = pre.Literal!;
                int minBack = pre.MinBack;
                int maxBack = pre.MaxBack;
                var sp = fn.LoadLocal(locSearchPos);
                var locInnerScan = fn.DeclareLocalI32();
                fn.StoreLocal(locInnerScan, minBack == 0 ? sp : fn.Add(sp, fn.ConstI32(minBack)));

                var lblFindBounded = fn.DefineLabel();
                fn.MarkLabel(lblFindBounded);
                var hit = fn.FindCharU16(bufText, fn.LoadLocal(locInnerScan), fn.ConstI32(lit[0]));
                fn.BranchIfTrue(fn.LtS(hit, fn.ConstI32(0)), lblDone);

                if (lit.Length > 1)
                {
                    var lblOk = fn.DefineLabel();
                    var lblMismatch = fn.DefineLabel();
                    if (lit.Length <= 8)
                    {
                        fn.BranchIfTrue(fn.GtS(hit, fn.Sub(textLen, fn.ConstI32(lit.Length))), lblDone);
                        var win = fn.CheckBufWindow(bufText, fn.Shl(hit, fn.ConstI32(1)), lit.Length * 2);
                        EmitWindowLiteralCheck(fn, win, 0, lit, lblMismatch);
                        fn.Jump(lblOk);
                    }
                    else
                    {
                        var ok = fn.MatchBytes(bufText, fn.Shl(hit, fn.ConstI32(1)), prefilterLitId!.Value, fn.ConstI32(0), fn.ConstI32(lit.Length * 2));
                        fn.BranchIfTrue(ok, lblOk);
                    }
                    fn.MarkLabel(lblMismatch);
                    fn.StoreLocal(locInnerScan, fn.Add(hit, fn.ConstI32(1)));
                    fn.Jump(lblFindBounded);
                    fn.MarkLabel(lblOk);
                }

                var cand = fn.Sub(hit, fn.ConstI32(maxBack));
                var cFinal = fn.Select(fn.GtS(cand, sp), cand, sp);
                fn.StoreLocal(locCand, cFinal);
                fn.BranchIfTrue(fn.GtS(fn.Add(cFinal, fn.ConstI32(minLen)), textLen), lblDone);
                break;
            }
        }
    }

    private static ValI32 EmitFindAsciiCharClass(
        IrFunctionBuilder fn,
        SimdScanners.CompiledCharClass cc,
        BufferId bufText,
        ValI32 startPos,
        DataId? bitmapDataId)
    {
        if (cc.FastKind == SimdScanners.CharClassFastKind.SingleChar)
            return fn.FindCharU16(bufText, startPos, fn.ConstI32(cc.C0));
        if (cc.FastKind == SimdScanners.CharClassFastKind.SingleRange)
            return fn.FindCharRangeU16(bufText, startPos, fn.ConstI32(cc.MinBmpChar), fn.ConstI32(cc.MaxBmpChar));
        return fn.FindCharBitmapU16(bufText, startPos, bitmapDataId!.Value);
    }

    /// <summary>
    /// Fuses a straight-line sequence of fixed-width match ops (MatchChar, MatchLiteral, MatchLiteralAsciiIC,
    /// MatchCharClass, fixed-count AtomicLoopCharClass, plus SetCaptureRegister) into ONE hoisted
    /// CheckBufWindow followed by zero-bounds-check WindowLoadU16/I32/I64 checks.
    /// Capture stores are emitted only after all character checks succeed!
    /// </summary>
    private static int TryEmitFusedFixedRun(
        IrFunctionBuilder fn,
        BytecodeProgram program,
        int[] code,
        List<int> opOffsets,
        HashSet<int> jumpTargetIps,
        int startIdx,
        BufferId bufText,
        BufferId bufScratch,
        ValI32 textLen,
        LocalI32 locPos,
        IrLabel failLbl,
        ValI32 argWriteCaps,
        bool needsBacktrack,
        bool needsCapsForExecution,
        Func<SimdScanners.CompiledCharClass, int, DataId> getCcTable,
        Action<int, ValI32> emitSetCaptureReg)
    {
        int totalChars = 0;
        int matchOpCount = 0;
        int lastMatchIdx = -1;
        List<(int RegIdx, int CharOff)>? deferredCaps = null;

        for (int k = startIdx; k < opOffsets.Count; k++)
        {
            int ip = opOffsets[k];
            if (k > startIdx && jumpTargetIps.Contains(ip))
                break;

            var op = (OpCode)code[ip];
            int stepChars;
            switch (op)
            {
                case OpCode.SetCaptureRegister:
                    deferredCaps ??= new List<(int, int)>(6);
                    deferredCaps.Add((code[ip + 1], totalChars));
                    continue;

                case OpCode.MatchChar:
                case OpCode.MatchCharClass:
                    stepChars = 1;
                    break;

                case OpCode.MatchLiteral:
                {
                    int litLen = program.Literals[code[ip + 1]].Length;
                    if (litLen is < 1 or > 8) goto doneScan;
                    stepChars = litLen;
                    break;
                }

                case OpCode.MatchLiteralAsciiIC:
                {
                    int litLen = program.AsciiIcLiterals[code[ip + 1]].Length;
                    if (litLen is < 1 or > 8) goto doneScan;
                    stepChars = litLen;
                    break;
                }

                case OpCode.AtomicLoopCharClass:
                {
                    int min = code[ip + 2];
                    int max = code[ip + 3];
                    if (min != max || min is < 1 or > 8) goto doneScan;
                    stepChars = min;
                    break;
                }

                default:
                    goto doneScan;
            }

            if (totalChars + stepChars > 32)
                break;

            totalChars += stepChars;
            matchOpCount++;
            lastMatchIdx = k;
        }
        doneScan:

        if (totalChars < 2 || matchOpCount == 0)
            return -1;

        // Also absorb any trailing SetCaptureRegister right after lastMatchIdx (e.g. closing ')' of IsoDate's (\d{2})!)
        int finalIdx = lastMatchIdx;
        while (finalIdx + 1 < opOffsets.Count)
        {
            int nextIp = opOffsets[finalIdx + 1];
            if (jumpTargetIps.Contains(nextIp)) break;
            if ((OpCode)code[nextIp] != OpCode.SetCaptureRegister) break;
            deferredCaps ??= new List<(int, int)>(6);
            deferredCaps.Add((code[nextIp + 1], totalChars));
            finalIdx++;
        }

        // Trim any deferred captures that were recorded past finalIdx (when loop broke before another match op)
        if (deferredCaps is not null)
        {
            deferredCaps.Clear();
            int offAcc = 0;
            for (int k = startIdx; k <= finalIdx; k++)
            {
                int ip = opOffsets[k];
                var op = (OpCode)code[ip];
                switch (op)
                {
                    case OpCode.SetCaptureRegister:
                        deferredCaps.Add((code[ip + 1], offAcc));
                        break;
                    case OpCode.MatchChar:
                    case OpCode.MatchCharClass:
                        offAcc += 1;
                        break;
                    case OpCode.MatchLiteral:
                        offAcc += program.Literals[code[ip + 1]].Length;
                        break;
                    case OpCode.MatchLiteralAsciiIC:
                        offAcc += program.AsciiIcLiterals[code[ip + 1]].Length;
                        break;
                    case OpCode.AtomicLoopCharClass:
                        offAcc += code[ip + 2];
                        break;
                }
            }
        }

        var p = fn.LoadLocal(locPos);
        fn.BranchIfTrue(fn.GtS(p, fn.Sub(textLen, fn.ConstI32(totalChars))), failLbl);
        var win = fn.CheckBufWindow(bufText, fn.Shl(p, fn.ConstI32(1)), totalChars * 2);

        int charOff = 0;
        for (int k = startIdx; k <= finalIdx; k++)
        {
            int ip = opOffsets[k];
            var op = (OpCode)code[ip++];
            switch (op)
            {
                case OpCode.SetCaptureRegister:
                    break;

                case OpCode.MatchChar:
                {
                    int ch = code[ip];
                    var c = fn.WindowLoadU16(win, charOff * 2);
                    fn.BranchIfTrue(fn.Ne(c, fn.ConstI32(ch)), failLbl);
                    charOff += 1;
                    break;
                }

                case OpCode.MatchLiteral:
                {
                    string lit = program.Literals[code[ip]];
                    EmitWindowLiteralCheck(fn, win, charOff * 2, lit, failLbl);
                    charOff += lit.Length;
                    break;
                }

                case OpCode.MatchLiteralAsciiIC:
                {
                    var ic = program.AsciiIcLiterals[code[ip]];
                    EmitWindowAsciiIcCheck(fn, win, charOff * 2, ic, failLbl);
                    charOff += ic.Length;
                    break;
                }

                case OpCode.MatchCharClass:
                {
                    int ccIdx = code[ip];
                    var cc = program.CharClasses[ccIdx];
                    var c = fn.WindowLoadU16(win, charOff * 2);
                    EmitCharClassBranchIfNoMatch(fn, cc, ccIdx, c, failLbl, getCcTable);
                    charOff += 1;
                    break;
                }

                case OpCode.AtomicLoopCharClass:
                {
                    int ccIdx = code[ip];
                    int count = code[ip + 1];
                    var cc = program.CharClasses[ccIdx];
                    for (int m = 0; m < count; m++)
                    {
                        var c = fn.WindowLoadU16(win, (charOff + m) * 2);
                        EmitCharClassBranchIfNoMatch(fn, cc, ccIdx, c, failLbl, getCcTable);
                    }
                    charOff += count;
                    break;
                }
            }
        }

        // All fixed-run characters matched! Commit deferred capture registers in one hoisted window when deterministic.
        if (deferredCaps is { Count: > 0 } && program.CaptureCount > 0)
        {
            if (!needsBacktrack)
            {
                void EmitBatchedCaps()
                {
                    int capBytes = (program.CaptureCount + 1) * 8;
                    var capWin = fn.CheckBufWindow(bufScratch, fn.ConstI32(0), capBytes, writable: true);
                    foreach (var (regIdx, cOff) in deferredCaps)
                    {
                        var val = cOff == 0 ? p : fn.Add(p, fn.ConstI32(cOff));
                        fn.WindowStoreI32(capWin, regIdx * 4, val);
                    }
                }
                if (needsCapsForExecution) EmitBatchedCaps();
                else fn.If(fn.Ne(argWriteCaps, fn.ConstI32(0)), EmitBatchedCaps);
            }
            else
            {
                foreach (var (regIdx, cOff) in deferredCaps)
                {
                    var val = cOff == 0 ? p : fn.Add(p, fn.ConstI32(cOff));
                    emitSetCaptureReg(regIdx, val);
                }
            }
        }

        fn.StoreLocal(locPos, fn.Add(p, fn.ConstI32(totalChars)));
        return finalIdx;
    }

    private static void EmitWindowLiteralCheck(
        IrFunctionBuilder fn,
        ValWindow win,
        int baseByteOffset,
        string lit,
        IrLabel failLbl)
    {
        int pos = 0;
        while (pos + 4 <= lit.Length)
        {
            long packed = (long)lit[pos]
                | ((long)lit[pos + 1] << 16)
                | ((long)lit[pos + 2] << 32)
                | ((long)lit[pos + 3] << 48);
            var v64 = fn.WindowLoadI64(win, baseByteOffset + pos * 2);
            fn.BranchIfTrue(fn.Ne(v64, fn.ConstI64(packed)), failLbl);
            pos += 4;
        }
        while (pos + 2 <= lit.Length)
        {
            int packed = lit[pos] | (lit[pos + 1] << 16);
            var v32 = fn.WindowLoadI32(win, baseByteOffset + pos * 2);
            fn.BranchIfTrue(fn.Ne(v32, fn.ConstI32(packed)), failLbl);
            pos += 2;
        }
        if (pos < lit.Length)
        {
            var v16 = fn.WindowLoadU16(win, baseByteOffset + pos * 2);
            fn.BranchIfTrue(fn.Ne(v16, fn.ConstI32(lit[pos])), failLbl);
        }
    }

    private static void EmitWindowAsciiIcCheck(
        IrFunctionBuilder fn,
        ValWindow win,
        int baseByteOffset,
        SimdScanners.AsciiIgnoreCaseLiteral ic,
        IrLabel failLbl)
    {
        int pos = 0;
        while (pos + 2 <= ic.Length)
        {
            int packedMask = ic.Mask[pos] | (ic.Mask[pos + 1] << 16);
            int packedLow = ic.Lowered[pos] | (ic.Lowered[pos + 1] << 16);
            var v32 = fn.WindowLoadI32(win, baseByteOffset + pos * 2);
            var folded = packedMask != 0 ? fn.Or(v32, fn.ConstI32(packedMask)) : v32;
            fn.BranchIfTrue(fn.Ne(folded, fn.ConstI32(packedLow)), failLbl);
            pos += 2;
        }
        if (pos < ic.Length)
        {
            var v16 = fn.WindowLoadU16(win, baseByteOffset + pos * 2);
            var folded = ic.Mask[pos] != 0 ? fn.Or(v16, fn.ConstI32(ic.Mask[pos])) : v16;
            fn.BranchIfTrue(fn.Ne(folded, fn.ConstI32(ic.Lowered[pos])), failLbl);
        }
    }

    private static void EmitBranchIfNotLineTerminator(IrFunctionBuilder fn, ValI32 ch, IrLabel notLineTermLbl)
    {
        var lblIsLt = fn.DefineLabel();
        fn.BranchIfTrue(fn.Eq(ch, fn.ConstI32('\n')), lblIsLt);
        fn.BranchIfTrue(fn.Eq(ch, fn.ConstI32('\r')), lblIsLt);
        fn.BranchIfTrue(fn.Eq(ch, fn.ConstI32(0x2028)), lblIsLt);
        fn.BranchIfTrue(fn.Eq(ch, fn.ConstI32(0x2029)), lblIsLt);
        fn.Jump(notLineTermLbl);
        fn.MarkLabel(lblIsLt);
    }

    private static ValI32 EmitIsAsciiWord(IrFunctionBuilder fn, ValI32 ch)
    {
        var isAlpha = fn.LtU(fn.Sub(fn.Or(ch, fn.ConstI32(32)), fn.ConstI32('a')), fn.ConstI32(26));
        var isDigit = fn.LtU(fn.Sub(ch, fn.ConstI32('0')), fn.ConstI32(10));
        var isUnder = fn.Eq(ch, fn.ConstI32('_'));
        return fn.Or(fn.Or(isAlpha, isDigit), isUnder);
    }

    private static void EmitCharClassBranchIfNoMatch(
        IrFunctionBuilder fn,
        SimdScanners.CompiledCharClass cc,
        int ccIdx,
        ValI32 ch,
        IrLabel failLbl,
        Func<SimdScanners.CompiledCharClass, int, DataId> getCcTable)
    {
        if (cc.FastKind == SimdScanners.CharClassFastKind.Any)
            return;

        if (cc.FastKind == SimdScanners.CharClassFastKind.SingleChar)
        {
            fn.BranchIfTrue(fn.Ne(ch, fn.ConstI32(cc.C0)), failLbl);
            return;
        }

        if (cc.FastKind == SimdScanners.CharClassFastKind.SingleRange)
        {
            fn.BranchIfTrue(fn.GtU(fn.Sub(ch, fn.ConstI32(cc.MinBmpChar)), fn.ConstI32(cc.MaxBmpChar - cc.MinBmpChar)), failLbl);
            return;
        }

        if (cc.FastKind == SimdScanners.CharClassFastKind.NegatedSingleChar)
        {
            fn.BranchIfTrue(fn.Eq(ch, fn.ConstI32(cc.C0)), failLbl);
            return;
        }

        if (cc.FastKind == SimdScanners.CharClassFastKind.NegatedSingleRange)
        {
            fn.BranchIfTrue(fn.LeU(fn.Sub(ch, fn.ConstI32(cc.C0)), fn.ConstI32(cc.C1 - cc.C0)), failLbl);
            return;
        }

        if (cc.IsAsciiOnly)
        {
            fn.BranchIfTrue(fn.GeS(ch, fn.ConstI32(128)), failLbl);
            var tbl = getCcTable(cc, ccIdx);
            fn.BranchIfFalse(fn.DataLoadU8(tbl, ch), failLbl);
            return;
        }

        // Negated BMP class: ASCII uses 128-byte lookup table; non-ASCII checks ComplementRanges
        var lblNonAscii = fn.DefineLabel();
        var lblOk = fn.DefineLabel();
        fn.BranchIfTrue(fn.GeS(ch, fn.ConstI32(128)), lblNonAscii);
        var tbl2 = getCcTable(cc, ccIdx);
        fn.BranchIfFalse(fn.DataLoadU8(tbl2, ch), failLbl);
        fn.Jump(lblOk);

        fn.MarkLabel(lblNonAscii);
        if (cc.ComplementRanges is { Length: > 0 } comps)
        {
            foreach (var r in comps)
            {
                if (r.End < 128) continue;
                int start = Math.Max(r.Start, 128);
                if (start == r.End)
                    fn.BranchIfTrue(fn.Eq(ch, fn.ConstI32(start)), failLbl);
                else
                    fn.BranchIfTrue(fn.LeU(fn.Sub(ch, fn.ConstI32(start)), fn.ConstI32(r.End - start)), failLbl);
            }
        }
        else
        {
            foreach (var r in cc.Ranges)
            {
                if (r.End < 128) continue;
                int start = Math.Max(r.Start, 128);
                int end = Math.Min(r.End, 0xFFFF);
                if (start > end) continue;
                if (start == end)
                    fn.BranchIfTrue(fn.Eq(ch, fn.ConstI32(start)), lblOk);
                else
                    fn.BranchIfTrue(fn.LeU(fn.Sub(ch, fn.ConstI32(start)), fn.ConstI32(end - start)), lblOk);
            }
            fn.Jump(failLbl);
        }
        fn.MarkLabel(lblOk);
    }

    private static void EmitSkipCharClassRun(
        IrFunctionBuilder fn,
        SimdScanners.CompiledCharClass cc,
        int ccIdx,
        BufferId bufText,
        ValI32 textLen,
        LocalI32 locPos,
        int min,
        int max,
        IrLabel failLbl,
        Func<SimdScanners.CompiledCharClass, int, DataId> getCcBitmap,
        Func<SimdScanners.CompiledCharClass, int, DataId> getCcTable,
        ref LocalI32? sharedSkipStart,
        ref LocalI32? sharedSkipLimit)
    {
        if (min == max && min is > 0 and <= 8 && cc.FastKind == SimdScanners.CharClassFastKind.SingleRange)
        {
            var p = fn.LoadLocal(locPos);
            fn.BranchIfTrue(fn.GtS(p, fn.Sub(textLen, fn.ConstI32(min))), failLbl);
            var win = fn.CheckBufWindow(bufText, fn.Shl(p, fn.ConstI32(1)), min * 2);
            int lo = cc.MinBmpChar;
            int width = cc.MaxBmpChar - lo;
            for (int k = 0; k < min; k++)
            {
                var c = fn.WindowLoadU16(win, k * 2);
                fn.BranchIfTrue(fn.GtU(fn.Sub(c, fn.ConstI32(lo)), fn.ConstI32(width)), failLbl);
            }
            fn.StoreLocal(locPos, fn.Add(p, fn.ConstI32(min)));
            return;
        }

        var startP = fn.LoadLocal(locPos);

        if (min > 0)
            fn.BranchIfTrue(fn.GtS(fn.Add(startP, fn.ConstI32(min)), textLen), failLbl);

        if (max == int.MaxValue && cc.FastKind == SimdScanners.CharClassFastKind.Any)
        {
            fn.StoreLocal(locPos, textLen);
            return;
        }

        LocalI32 locStart = default;
        if (min > 0)
        {
            sharedSkipStart ??= fn.DeclareLocalI32();
            locStart = sharedSkipStart.Value;
            fn.StoreLocal(locStart, startP);
        }

        if (max == int.MaxValue && cc.FastKind == SimdScanners.CharClassFastKind.SingleRange)
        {
            var endP = fn.SkipCharRangeU16(bufText, startP, fn.ConstI32(cc.MinBmpChar), fn.ConstI32(cc.MaxBmpChar));
            if (min > 0)
                fn.BranchIfTrue(fn.LtS(fn.Sub(endP, fn.LoadLocal(locStart)), fn.ConstI32(min)), failLbl);
            fn.StoreLocal(locPos, endP);
            return;
        }

        if (max == int.MaxValue && cc.IsAsciiOnly)
        {
            var bmpId = getCcBitmap(cc, ccIdx);
            var endP = fn.SkipCharBitmapU16(bufText, startP, bmpId);
            if (min > 0)
                fn.BranchIfTrue(fn.LtS(fn.Sub(endP, fn.LoadLocal(locStart)), fn.ConstI32(min)), failLbl);
            fn.StoreLocal(locPos, endP);
            return;
        }

        // For unbounded negated BMP classes (e.g. [^\s]* or [^>]*), accelerate ASCII runs via SIMD SkipCharBitmapU16
        // and only step scalar for non-ASCII characters!
        if (max == int.MaxValue && !cc.IsAsciiOnly && cc.FastKind != SimdScanners.CharClassFastKind.SingleChar)
        {
            var bmpId = getCcBitmap(cc, ccIdx);
            var lblNegLoop = fn.DefineLabel();
            var lblNegDone = fn.DefineLabel();
            fn.MarkLabel(lblNegLoop);
            var curN = fn.LoadLocal(locPos);
            var skipped = fn.SkipCharBitmapU16(bufText, curN, bmpId);
            fn.StoreLocal(locPos, skipped);
            fn.BranchIfTrue(fn.GeU(skipped, textLen), lblNegDone);
            var stopC = fn.BufLoadU16(bufText, fn.Shl(skipped, fn.ConstI32(1)));
            fn.BranchIfTrue(fn.LtS(stopC, fn.ConstI32(128)), lblNegDone);
            EmitCharClassBranchIfNoMatch(fn, cc, ccIdx, stopC, lblNegDone, getCcTable);
            fn.StoreLocal(locPos, fn.Add(skipped, fn.ConstI32(1)));
            fn.Jump(lblNegLoop);

            fn.MarkLabel(lblNegDone);
            if (min > 0)
                fn.BranchIfTrue(fn.LtS(fn.Sub(fn.LoadLocal(locPos), fn.LoadLocal(locStart)), fn.ConstI32(min)), failLbl);
            return;
        }

        // General bounded loop
        LocalI32? locLimit = null;
        if (max < int.MaxValue)
        {
            sharedSkipLimit ??= fn.DeclareLocalI32();
            locLimit = sharedSkipLimit.Value;
            var maxEnd = fn.Add(startP, fn.ConstI32(max));
            fn.StoreLocal(locLimit.Value, fn.Select(fn.LtS(maxEnd, textLen), maxEnd, textLen));
        }

        var lblLoop = fn.DefineLabel();
        var lblDone = fn.DefineLabel();
        fn.MarkLabel(lblLoop);
        var cur = fn.LoadLocal(locPos);
        fn.BranchIfTrue(locLimit.HasValue ? fn.GeS(cur, fn.LoadLocal(locLimit.Value)) : fn.GeU(cur, textLen), lblDone);
        var ch = fn.BufLoadU16(bufText, fn.Shl(cur, fn.ConstI32(1)));
        EmitCharClassBranchIfNoMatch(fn, cc, ccIdx, ch, lblDone, getCcTable);
        fn.StoreLocal(locPos, fn.Add(cur, fn.ConstI32(1)));
        fn.Jump(lblLoop);

        fn.MarkLabel(lblDone);
        if (min > 0)
            fn.BranchIfTrue(fn.LtS(fn.Sub(fn.LoadLocal(locPos), fn.LoadLocal(locStart)), fn.ConstI32(min)), failLbl);
    }
}
#else
public sealed class CompiledMicroJitArtifact : IDisposable
{
    public bool IsDisposed => true;
    public int MachineCodeBytes => 0;
    internal bool TryAddOwner() => false;
    internal void ReleaseOwner() { }
    public void Dispose() { }
}

public static class MicroJitCompiler
{
    public static bool IsSupported => false;
    public static CompiledMicroJitArtifact? TryCompile(BytecodeProgram program) => null;
}
#endif
