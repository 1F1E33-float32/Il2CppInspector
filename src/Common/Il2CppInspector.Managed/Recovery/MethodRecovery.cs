using System.Collections.Concurrent;
using System.Collections.Immutable;
using Il2CppInspector.Managed.Analysis;
using Il2CppInspector.Managed.Analysis.DataFlow;
using Il2CppInspector.Managed.Analysis.Ssa;
using Il2CppInspector.Managed.Frontends;
using Il2CppInspector.Managed.Intermediate;
using Il2CppInspector.Managed.Recovery.Layout;
using Il2CppInspector.Managed.Recovery.Passes;
using Il2CppInspector.Managed.Recovery.Types;
using Il2CppInspector.Reflection;
using MethodImplAttributes = System.Reflection.MethodImplAttributes;

namespace Il2CppInspector.Managed.Recovery;

/// <summary>Coordinates SSA analysis, runtime layout resolution and iterative managed semantic recovery for IL2CPP methods.</summary>
public sealed class MethodRecovery
{
    private sealed class SharedTranslationEntry(int remainingUses)
    {
        public int RemainingUses = remainingUses;
        public IrMethodBody SimplifiedBody;
        public TranslationResult Untranslated;
        public volatile bool Computed;
    }

    private ConcurrentDictionary<ulong, SharedTranslationEntry> _sharedTranslations;
    private Dictionary<MethodBase, ImmutableArray<MethodBase>> _genericInstantiations;
    private readonly Lock _genericIndexLock = new();
    private readonly NativeCallBoundaryRecoverer _nativeCallBoundaries;
    private readonly NativeMethodCloneRecoverer _nativeMethodClones;

    public IManagedFrontend Frontend { get; }
    public Il2CppRuntimeLayout Layout { get; }

    public MethodRecovery(IManagedFrontend frontend, Il2CppRuntimeLayout layout = null)
    {
        ArgumentNullException.ThrowIfNull(frontend);
        if (frontend.TypeModel is null)
            throw new ArgumentException("Managed semantic recovery requires a frontend bound to a TypeModel.", nameof(frontend));
        if (layout is not null && !ReferenceEquals(layout.TypeModel, frontend.TypeModel))
            throw new ArgumentException("The runtime layout must belong to the frontend's TypeModel.", nameof(layout));

        Frontend = frontend;
        _nativeCallBoundaries = new(frontend);
        Layout = layout ?? new Il2CppRuntimeLayout(frontend.TypeModel);
        Layout.ResolveRuntimeTypeGlobals(frontend);
        _nativeMethodClones = new(frontend, Layout);
    }

    internal void PrepareSharedTranslations(IEnumerable<MethodBase> candidateMethods)
    {
        var genericMap = EnsureGenericInstantiationIndex();
        var counts = new Dictionary<ulong, int>();
        foreach (var m in candidateMethods)
        {
            if (m is null || m.IsAbstract)
                continue;
            if (!m.ContainsGenericParameters)
            {
                if (m.VirtualAddress is { Start: > 0 } addr)
                    counts[addr.Start] = counts.GetValueOrDefault(addr.Start) + 1;
            }
            else if (genericMap.TryGetValue(m.RootDefinition, out var specs))
            {
                foreach (var spec in specs)
                {
                    if (spec.VirtualAddress is { Start: > 0 } specAddr)
                        counts[specAddr.Start] = counts.GetValueOrDefault(specAddr.Start) + 1;
                }
            }
        }

        var shared = new ConcurrentDictionary<ulong, SharedTranslationEntry>();
        foreach (var (addr, count) in counts)
        {
            if (count > 1)
                shared.TryAdd(addr, new(count));
        }
        _sharedTranslations = shared.IsEmpty ? null : shared;
    }

    /// <summary>Translates, simplifies and recovers the managed body of <paramref name="method"/>.</summary>
    public RecoveryResult Recover(MethodBase method, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(method);
        if (!ReferenceEquals(method.Assembly.Model, Frontend.TypeModel))
            throw new ArgumentException("The method must belong to this recovery instance's TypeModel.", nameof(method));

        if (method.IsAbstract)
            return new(RecoveryStatus.NoBody, null, []);

        if (method.ContainsGenericParameters)
            return RecoverOpenGenericMethod(method, cancellationToken);

        return RecoverSingleMethod(method, method.VirtualAddress?.Start ?? 0, cancellationToken);
    }

    private RecoveryResult RecoverOpenGenericMethod(MethodBase openMethod, CancellationToken cancellationToken)
    {
        if ((openMethod.MethodImplementationFlags & (MethodImplAttributes.InternalCall | MethodImplAttributes.Runtime)) != 0)
        {
            return new(RecoveryStatus.NoBody, null, []);
        }

        var genericMap = EnsureGenericInstantiationIndex();
        if (!genericMap.TryGetValue(openMethod.RootDefinition, out var candidates) || candidates.IsEmpty)
        {
            return new(
                RecoveryStatus.Unsupported,
                null,
                [new(0, $"Open generic method '{openMethod.DeclaringType.Name}.{openMethod.Name}' has no compiled instantiation in the binary.")]
            );
        }

        RecoveryResult firstPartial = null;
        RecoveryResult firstAttempt = null;
        for (var i = 0; i < candidates.Length; i++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var candidate = candidates[i];
            var startAddress = candidate.VirtualAddress?.Start ?? 0;
            using var scope = GenericSubstitutionScope.Enter(openMethod, candidate);
            var attempt = RecoverSingleMethod(openMethod, startAddress, cancellationToken);
            if (attempt.Status == RecoveryStatus.Complete)
            {
                ReleaseUnusedCandidateTranslations(candidates, i + 1);
                return attempt;
            }
            if (attempt.Status == RecoveryStatus.Partial && firstPartial is null)
                firstPartial = attempt;
            firstAttempt ??= attempt;
        }

        return firstPartial
            ?? firstAttempt
            ?? new(
                RecoveryStatus.Unsupported,
                null,
                [new(0, $"Open generic method '{openMethod.DeclaringType.Name}.{openMethod.Name}' could not be lifted from compiled instantiations.")]
            );
    }

    private void ReleaseUnusedCandidateTranslations(ImmutableArray<MethodBase> candidates, int startIndex)
    {
        if (_sharedTranslations is not { } cache)
            return;
        for (var i = startIndex; i < candidates.Length; i++)
        {
            var addr = candidates[i].VirtualAddress?.Start ?? 0;
            if (addr > 0 && cache.TryGetValue(addr, out var entry) && Interlocked.Decrement(ref entry.RemainingUses) <= 0)
                cache.TryRemove(addr, out _);
        }
    }

    private RecoveryResult RecoverSingleMethod(MethodBase method, ulong startAddress, CancellationToken cancellationToken)
    {
        if (startAddress > 0 && _sharedTranslations is { } cache && cache.TryGetValue(startAddress, out var entry))
        {
            try
            {
                return RecoverWithSharedEntry(method, startAddress, entry, cancellationToken);
            }
            finally
            {
                if (Interlocked.Decrement(ref entry.RemainingUses) <= 0)
                    cache.TryRemove(startAddress, out _);
            }
        }

        var translated = Frontend.Translate(method, cancellationToken);
        if (translated.Status == TranslationStatus.NoBody)
        {
            return new(RecoveryStatus.NoBody, null, [.. translated.Diagnostics.Select(static d => new RecoveryDiagnostic(d.Address, d.Message))]);
        }
        if (translated.Status == TranslationStatus.Unsupported)
        {
            return new(
                RecoveryStatus.Unsupported,
                null,
                [.. translated.Diagnostics.Select(static d => new RecoveryDiagnostic(d.Address, d.Message))]
            );
        }

        var simplified = MethodAnalysis.Simplify(translated.Body, cancellationToken).Body;
        return RecoverCore(method, startAddress, simplified, cancellationToken);
    }

    private RecoveryResult RecoverWithSharedEntry(
        MethodBase method,
        ulong startAddress,
        SharedTranslationEntry entry,
        CancellationToken cancellationToken
    )
    {
        try
        {
            _ = Frontend.BindMethodSignature(method);
        }
        catch (NotSupportedException ex)
        {
            return new(RecoveryStatus.Unsupported, null, [new(startAddress, ex.Message)]);
        }

        if (!entry.Computed)
        {
            lock (entry)
            {
                if (!entry.Computed)
                {
                    var tr = Frontend.Translate(method, cancellationToken);
                    if (tr.Status == TranslationStatus.Translated)
                        entry.SimplifiedBody = MethodAnalysis.Simplify(tr.Body, cancellationToken).Body;
                    else
                        entry.Untranslated = tr;
                    entry.Computed = true;
                }
            }
        }

        if (entry.SimplifiedBody is null)
        {
            var ut = entry.Untranslated;
            var status = ut.Status == TranslationStatus.NoBody ? RecoveryStatus.NoBody : RecoveryStatus.Unsupported;
            return new(status, null, [.. ut.Diagnostics.Select(static d => new RecoveryDiagnostic(d.Address, d.Message))]);
        }

        return RecoverCore(method, startAddress, entry.SimplifiedBody, cancellationToken);
    }

    /// <summary>Recovers managed semantics from an already-translated SSA method body.</summary>
    public RecoveryResult RecoverTranslatedBody(MethodBase method, IrMethodBody simplifiedBody, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ArgumentNullException.ThrowIfNull(method);
        ArgumentNullException.ThrowIfNull(simplifiedBody);
        if (!ReferenceEquals(method.Assembly.Model, Frontend.TypeModel))
            throw new ArgumentException("The method must belong to this recovery instance's TypeModel.", nameof(method));

        var startAddress = method.VirtualAddress?.Start ?? 0;
        if (method.ContainsGenericParameters && GenericSubstitutionScope.Current is null)
        {
            return new(
                RecoveryStatus.Unsupported,
                null,
                [new(startAddress, $"Method '{method.DeclaringType.Name}.{method.Name}' requires a generic instantiation context.")]
            );
        }

        return RecoverCore(method, startAddress, simplifiedBody, cancellationToken);
    }

    private RecoveryResult RecoverCore(MethodBase method, ulong startAddress, IrMethodBody simplifiedBody, CancellationToken cancellationToken)
    {
        AbiMethodSignature nativeSignature;
        try
        {
            nativeSignature = Frontend.BindMethodSignature(method);
        }
        catch (NotSupportedException ex)
        {
            return new(RecoveryStatus.Unsupported, null, [new(startAddress, ex.Message)]);
        }

        try
        {
            if (Frontend.IsRuntimeInternalCallWrapper(method, simplifiedBody))
                return new(RecoveryStatus.NoBody, null, []);
            var working = MemoryAccessNormalizer.NormalizeAbiParameters(simplifiedBody, nativeSignature);
            working = UnsafeIntrinsicRecoverer.Rewrite(working, method, nativeSignature, Layout);
            var beforeInitialRewrite = working;
            working = GuardAndHelperRewriter.Rewrite(working, method, Frontend, Layout, nativeSignature);
            if (!ReferenceEquals(working, beforeInitialRewrite))
                working = RecoveryFinalizer.SimplifyGraph(working);
            cancellationToken.ThrowIfCancellationRequested();

            var preSegregatedBody = working;
            var initialTypes = ManagedTypePropagation.Analyze(working, method, Frontend, Layout, nativeSignature);
            var (segregated, localSlots) = StackFrameSegregator.Segregate(working, Frontend, Layout, initialTypes);
            working = segregated;
            var retriedSeparateLifetimes = false;
            var nativeInliner = new NativeControlFlowInliner();

            while (true)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var before = working;

                working = GuardAndHelperRewriter.Rewrite(working, method, Frontend, Layout, nativeSignature);
                if (!ReferenceEquals(working, before))
                    working = RecoveryFinalizer.SimplifyGraph(working);
                var valueTypes = ManagedTypePropagation.Analyze(working, method, Frontend, Layout, nativeSignature);
                var boundaries = _nativeCallBoundaries.Rewrite(working, valueTypes, method);
                if (!ReferenceEquals(boundaries, working))
                {
                    working = boundaries;
                    valueTypes = ManagedTypePropagation.Analyze(working, method, Frontend, Layout, nativeSignature);
                }
                var disjointOffsets = MemoryAccessNormalizer.NormalizeDisjointBitwiseOffsets(working);
                if (!ReferenceEquals(disjointOffsets, working))
                {
                    working = RecoveryFinalizer.SimplifyGraph(disjointOffsets);
                    valueTypes = ManagedTypePropagation.Analyze(working, method, Frontend, Layout, nativeSignature);
                }
                var alignedArrays = MemoryAccessNormalizer.NormalizeAlignedArrayAddresses(working, Layout, valueTypes);
                if (!ReferenceEquals(alignedArrays, working))
                {
                    working = alignedArrays;
                    valueTypes = ManagedTypePropagation.Analyze(working, method, Frontend, Layout, nativeSignature);
                }
                var pinnableReferences = MemoryAndCallRecoverer.RecoverPinnableSpanReferences(working, valueTypes, Layout, method);
                if (!ReferenceEquals(pinnableReferences, working))
                {
                    working = pinnableReferences;
                    continue;
                }
                var selectedAddresses = MemoryAccessNormalizer.SplitSelectedAddresses(working, valueTypes);
                if (!ReferenceEquals(selectedAddresses, working))
                {
                    working = selectedAddresses;
                    valueTypes = ManagedTypePropagation.Analyze(working, method, Frontend, Layout, nativeSignature);
                }
                var normalizedAddresses = MemoryAccessNormalizer.NormalizeMergedAddresses(working, Layout, valueTypes);
                if (!ReferenceEquals(normalizedAddresses, working))
                {
                    working = normalizedAddresses;
                    valueTypes = ManagedTypePropagation.Analyze(working, method, Frontend, Layout, nativeSignature);
                }
                // Runtime helpers and generic contexts can expose typed stack uses only after
                // earlier rewrites. Retry segregation once those uses become available.
                var beforeSegregation = working;
                (working, localSlots) = StackFrameSegregator.Segregate(working, Frontend, Layout, valueTypes, existingSlots: localSlots);
                if (!ReferenceEquals(working, beforeSegregation))
                    valueTypes = ManagedTypePropagation.Analyze(working, method, Frontend, Layout, nativeSignature);
                var rebased = StackFrameSegregator.RebaseSlotAccesses(working, localSlots, Layout);
                if (!ReferenceEquals(rebased, working))
                {
                    working = rebased;
                    continue;
                }
                var copied = AggregateCopyRecoverer.Rewrite(working, Layout, valueTypes, nativeSignature);
                if (!ReferenceEquals(copied, working))
                {
                    working = copied;
                    continue;
                }
                var expanded = nativeInliner.Rewrite(working, Frontend, Layout, valueTypes, ref localSlots, onlyTraps: true, callerMethod: method);
                if (!ReferenceEquals(expanded, working))
                {
                    working = expanded;
                    continue;
                }
                var (recovered, memoryChanged) = MemoryAndCallRecoverer.Recover(working, Frontend, Layout, valueTypes, method);
                working = recovered;

                if (memoryChanged || !ReferenceEquals(working, before))
                    working = RecoveryFinalizer.SimplifyGraph(working);
                else
                {
                    // Resolve calls and aggregate transfers before choosing types for
                    // independent lifetimes of the same physical frame address.
                    if (localSlots.IsEmpty)
                        (working, localSlots) = StackFrameSegregator.Segregate(working, Frontend, Layout, valueTypes, separateLifetimes: true);
                    else if (!retriedSeparateLifetimes && HasUnresolvedSlotAccess(working, valueTypes))
                    {
                        retriedSeparateLifetimes = true;
                        var retrySegregated = preSegregatedBody;
                        ImmutableArray<ManagedLocalSlot> retrySlots;
                        IrMethodBody prior;
                        do
                        {
                            cancellationToken.ThrowIfCancellationRequested();
                            prior = retrySegregated;
                            var retryTypes = ManagedTypePropagation.Analyze(prior, method, Frontend, Layout, nativeSignature);
                            (retrySegregated, retrySlots) = StackFrameSegregator.Segregate(
                                prior,
                                Frontend,
                                Layout,
                                retryTypes,
                                separateLifetimes: true
                            );
                            // Spill forwarding and split copies can expose typed slot
                            // accesses before segregation has allocated any CLR locals.
                        } while (retrySlots.IsEmpty && !ReferenceEquals(prior, retrySegregated));
                        if (!retrySlots.IsEmpty)
                        {
                            working = retrySegregated;
                            localSlots = retrySlots;
                            nativeInliner = new NativeControlFlowInliner();
                            continue;
                        }
                    }
                    if (ReferenceEquals(working, before))
                        working = StackFrameSegregator.PromoteScalarSlots(working, localSlots);
                    if (ReferenceEquals(working, before))
                        working = MemoryAndCallRecoverer.RecoverProjectedFieldLoads(working, valueTypes, Layout);
                    if (ReferenceEquals(working, before))
                        working = MemoryAndCallRecoverer.RecoverSpanElementAccesses(working, valueTypes, Layout, method);
                    if (ReferenceEquals(working, before))
                        working = MemoryAndCallRecoverer.RecoverSlicedSpans(working, valueTypes, Layout, method, nativeSignature);
                    if (ReferenceEquals(working, before))
                        working = MemoryAndCallRecoverer.RecoverExtendedReferenceJoins(working, valueTypes);
                    if (ReferenceEquals(working, before))
                        working = MemoryAndCallRecoverer.RecoverMergedSpans(working, valueTypes, Layout, method, ref localSlots);
                    if (ReferenceEquals(working, before))
                        working = GuardAndHelperRewriter.RecoverArrayElementTypeTest(working, Frontend, Layout, valueTypes);
                    if (ReferenceEquals(working, before))
                        working = GuardAndHelperRewriter.RecoverNullAccesses(working, valueTypes, Layout);
                    if (ReferenceEquals(working, before))
                        working = GuardAndHelperRewriter.RefineCastAliases(working, valueTypes);
                    if (ReferenceEquals(working, before))
                        working = GuardAndHelperRewriter.RefineCheckedReceivers(working, valueTypes);
                    if (ReferenceEquals(working, before))
                        working = NativeLeafInliner.Rewrite(working, Frontend, Layout, valueTypes);
                    if (ReferenceEquals(working, before))
                        working = nativeInliner.Rewrite(working, Frontend, Layout, valueTypes, ref localSlots, callerMethod: method);
                    if (ReferenceEquals(working, before))
                        working = _nativeMethodClones.Rewrite(working, valueTypes, method);
                    if (ReferenceEquals(working, before))
                    {
                        // Eliminating unused metadata reads can expose guards and
                        // dispatch blocks that previously contained extra loads.
                        working = RecoveryFinalizer.SweepDeadRuntimePointerLoads(
                            working,
                            method,
                            Frontend,
                            Layout,
                            nativeSignature,
                            out var removedLoads
                        );
                        if (!removedLoads)
                            break;
                    }
                }
            }

            cancellationToken.ThrowIfCancellationRequested();
            var result = RecoveryFinalizer.Finalize(method, working, nativeSignature, localSlots, Frontend, Layout);
            if (result.Status == RecoveryStatus.Partial && _nativeCallBoundaries.IsDirectRuntimeDeclaration(method, simplifiedBody, nativeSignature))
                return new(RecoveryStatus.NoBody, null, []);
            return result;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (InvalidDataException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new(RecoveryStatus.Failed, null, [new(startAddress, $"Managed recovery failed: {ex.Message}")]);
        }
    }

    private static bool HasUnresolvedSlotAccess(IrMethodBody body, ImmutableArray<ManagedValueType> valueTypes)
    {
        var defUse = new DefUseIndex(body);
        foreach (var inst in body.Blocks.SelectMany(static b => b.Instructions))
        {
            IrValue ptr;
            if (inst is IrLoad ld)
                ptr = ld.Pointer;
            else if (inst is IrStore st)
                ptr = st.Pointer;
            else
                continue;
            var expr = AddressAnalysis.DecomposePointer(ptr, defUse);
            var root = expr.Base ?? ptr;
            if ((uint)root.Id < (uint)valueTypes.Length && valueTypes[root.Id].Kind == ManagedValueKind.StackSlotAddress)
                return true;
        }
        return false;
    }

    private Dictionary<MethodBase, ImmutableArray<MethodBase>> EnsureGenericInstantiationIndex()
    {
        if (_genericInstantiations is not null)
            return _genericInstantiations;

        lock (_genericIndexLock)
        {
            if (_genericInstantiations is not null)
                return _genericInstantiations;

            MethodBase[] allGenericSpecs;
            lock (Frontend.TypeModel)
                allGenericSpecs = [.. Frontend.TypeModel.GenericMethods.Values];

            var byRoot = new Dictionary<MethodBase, List<MethodBase>>();
            foreach (var spec in allGenericSpecs)
            {
                if (spec is null || spec.ContainsGenericParameters || spec.VirtualAddress is not { Start: > 0 } || spec.RootDefinition is null)
                    continue;
                if (!byRoot.TryGetValue(spec.RootDefinition, out var list))
                    byRoot.Add(spec.RootDefinition, list = []);
                list.Add(spec);
            }

            var finalized = new Dictionary<MethodBase, ImmutableArray<MethodBase>>(byRoot.Count);
            foreach (var (root, candidates) in byRoot)
            {
                var best = candidates
                    .OrderByDescending(ScoreCanonicalCandidate)
                    .DistinctBy(static m => m.VirtualAddress.Value.Start)
                    .Take(3)
                    .ToImmutableArray();
                finalized[root] = best;
            }

            _genericInstantiations = finalized;
            return finalized;
        }
    }

    private static int ScoreCanonicalCandidate(MethodBase candidate)
    {
        var tArgs = candidate.DeclaringType.GetGenericArguments();
        var mArgs = candidate.GetGenericArguments();
        var total = tArgs.Length + mArgs.Length;
        var allReference = true;
        var hasFullySharedPlaceholder = false;
        var nonAmbientRefs = 0;

        foreach (var a in tArgs)
            AccumulateArg(a);
        foreach (var a in mArgs)
            AccumulateArg(a);

        if (hasFullySharedPlaceholder)
            return -100_000;

        var distinctCount = tArgs.Concat(mArgs).Distinct().Count();
        return (allReference ? 10_000 : 0) + (distinctCount == total ? 2_000 : distinctCount * 100) + (nonAmbientRefs * 50);

        void AccumulateArg(TypeInfo arg)
        {
            if (GenericSubstitutionScope.ContainsFullySharedGenericPlaceholder(arg))
            {
                hasFullySharedPlaceholder = true;
                return;
            }
            if (arg is null || arg.IsValueType || arg.IsByRef || arg.IsPointer)
            {
                allReference = false;
                return;
            }
            if (!arg.IsPrimitive && arg.FullName is not ("System.Object" or "System.String" or "System.Type" or "System.Array"))
                nonAmbientRefs++;
        }
    }
}
