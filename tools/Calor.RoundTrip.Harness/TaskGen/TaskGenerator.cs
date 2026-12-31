using Calor.Compiler.Migration;

namespace Calor.RoundTrip.Harness.TaskGen;

/// <summary>
/// The task-generation orchestrator (D-W4.1, Slice C). ENUMERATES native regions first, then sites
/// mutations within them (mutate-then-convert), collects clause-(a)/(b) + D-W4.3 attribution
/// evidence via the round-trip pipeline primitives, decides each candidate with the pure
/// <see cref="EligibilityPredicate"/>, and writes eligible task bundles + a full exclusion-accounting
/// report. It does NOT run agents — it produces the substrate the Slice-E dry-run consumes.
/// </summary>
public sealed class TaskGenerator
{
    private readonly RoundTripPipeline _pipeline = new();

    /// <summary>Generate bundles for one project. Returns native fraction, bundles, and exclusion accounting.</summary>
    public async Task<TaskGenProjectResult> GenerateForProjectAsync(RoundTripConfig project, TaskGenOptions options)
    {
        var workRoot = options.WorkRoot ?? Path.Combine(Path.GetTempPath(), "calor-taskgen", project.ProjectName);
        Directory.CreateDirectory(workRoot);
        var accounting = new ExclusionAccounting();
        var bundles = new List<TaskBundle>();

        Console.WriteLine($"[{project.ProjectName}] Step 1/4: baseline suite + native-region enumeration (mutate-then-convert prefilter)");

        // --- Baseline suite on the pristine (unmutated) source: both arms share this baseline. ---
        var baseDir = _pipeline.PrepareWorkingCopy(Clone(project, Path.Combine(workRoot, "baseline")));
        var baseBuild = await _pipeline.BuildProjectAsync(baseDir, project);
        var baseline = await _pipeline.RunTestsAsync(baseDir, project, noBuild: baseBuild.Succeeded);
        Console.WriteLine($"[{project.ProjectName}]   baseline: {baseline.Passed}/{baseline.TotalTests} passed");

        // --- Native-region enumeration: convert the pristine library, build+recover, measure fidelity. ---
        var nativeDir = _pipeline.PrepareWorkingCopy(Clone(project, Path.Combine(workRoot, "native-probe")));
        var probeReport = new RoundTripReport { ProjectName = project.ProjectName };
        var nativeResults = await _pipeline.ConvertAndReplaceAsync(nativeDir, project, probeReport);
        var nativeBuild = await _pipeline.BuildProjectAsync(nativeDir, project);
        if (!nativeBuild.Succeeded)
            await _pipeline.RecoverBuildAsync(nativeDir, project, nativeResults);
        var coverage = ConversionCoverage.Compute(nativeResults, probeReport.ExcludedFileCount);
        var nativeFiles = nativeResults
            .Where(f => f.EligibleNativeSource)
            .Select(f => f.FilePath)
            .ToList();
        var nativeParseContexts =
            probeReport.EvaluatedParseContexts;
        var nativeParseResolutions =
            probeReport.EvaluatedParseResolutions;
        Console.WriteLine($"[{project.ProjectName}]   NativeFraction {coverage.NativeFraction:P1} " +
            $"({coverage.ConvertedNative} native of {coverage.TotalConvertibleFiles}); siting mutations in {nativeFiles.Count} native file(s)");

        // --- Enumerate candidates from the selected source(s), sited in native regions ONLY. ---
        var nativeSet = nativeFiles.ToHashSet(StringComparer.Ordinal);
        var enumerated = new List<MutationCandidate>();
        var candidateContexts =
            new Dictionary<MutationCandidate, ProjectFileParseContext>();
        IReadOnlyList<ProjectFileParseContext> ContextsFor(string relPath)
        {
            if (!nativeParseResolutions.TryGetValue(
                ProjectParseContextResolver.Canonicalize(
                    Path.Combine(nativeDir, relPath)),
                out var resolution))
            {
                throw new InvalidOperationException(
                    $"Native candidate '{relPath}' has no evaluated parse context.");
            }
            return resolution switch
            {
                ResolvedProjectFileParseContext resolved =>
                    [resolved.Context],
                AmbiguousProjectFileParseContext ambiguous =>
                    ambiguous.Contexts,
                _ => throw new InvalidOperationException(
                    $"Native candidate '{relPath}' has no usable evaluated parse context.")
            };
        }

        ProjectFileParseContext ContextFor(string relPath)
            => nativeParseContexts.TryGetValue(
                ProjectParseContextResolver.Canonicalize(
                    Path.Combine(nativeDir, relPath)),
                out var context)
                ? context
                : throw new InvalidOperationException(
                    $"Native candidate '{relPath}' has no evaluated parse context.");

        // LOGIC stratum — injected mutations (supplement): standard operators over native files.
        if (options.Strata.HasFlag(StratumSelection.Logic) && options.Sources.HasFlag(TaskSourceSelection.Injected))
        {
            foreach (var relPath in nativeFiles)
            {
                var absOriginal = Path.Combine(project.OriginalProjectPath, relPath);
                if (!File.Exists(absOriginal)) continue;
                var source = await File.ReadAllTextAsync(absOriginal);
                // NegateCondition always compiles, but inverts a whole branch (all-or-nothing coverage),
                // so it is dropped from the DEFAULT bounded set to keep the demo focused on point mutations;
                // the operator itself remains available in InjectedMutationOperators and unit-tested.
                AddCandidates(
                    ContextsFor(relPath),
                    context => InjectedMutationOperators.Enumerate(
                            source,
                            relPath,
                            context.ParseOptions)
                        .Where(candidate =>
                            candidate.Operator
                                != MutationOperatorKind.NegateCondition));
            }
        }

        // EXPRESSIBLE stratum — verification-addressable operators over native files (W4 dry-run
        // disposition). These carry an ExpectedCheck; the predicate applies the ADDITIONAL
        // addressability clause. The logic operators above are left untouched (PP-A2 measurement).
        if (options.Strata.HasFlag(StratumSelection.Expressible))
        {
            foreach (var relPath in nativeFiles)
            {
                var absOriginal = Path.Combine(project.OriginalProjectPath, relPath);
                if (!File.Exists(absOriginal)) continue;
                var source = await File.ReadAllTextAsync(absOriginal);
                AddCandidates(
                    ContextsFor(relPath),
                    context => ExpressibleMutationOperators.Enumerate(
                        source,
                        relPath,
                        context.ParseOptions));
            }

        }

        // Revert-upstream-bugfix (gold standard): mine fix commits, reintroduce the defect via a
        // source-hunk-only revert, and feed each through the SAME eligibility predicate. Supply-side
        // exclusions (multi-source-file / inseparable / not-native) are recorded up front so the
        // accounting is complete before any build/test cost is spent.
        // Revert-bugfix is a LOGIC-stratum real defect (mined upstream), so it is gated under the Logic stratum.
        if (options.Strata.HasFlag(StratumSelection.Logic) && options.Sources.HasFlag(TaskSourceSelection.Revert))
        {
            Console.WriteLine($"[{project.ProjectName}]   mining upstream bug-fix commits (revert source; scanning {options.RevertScanCommits} commits)...");
            var fixCommits = BugfixMiner.MineFixCommits(
                project.OriginalProjectPath, project.LibrarySourceRelativePath, options.RevertScanCommits);
            var revertCommits = BugfixMiner.SelectRevertCandidates(fixCommits);
            Console.WriteLine($"[{project.ProjectName}]   {fixCommits.Count} fix-shaped commit(s); {revertCommits.Count} with source+covering-test (revert candidates)");

            var minedOk = 0;
            foreach (var fc in revertCommits)
            {
                var res = BugfixMiner.TryBuildRevertCandidate(project.OriginalProjectPath, fc);
                if (res.Candidate != null)
                {
                    // Native-region prefilter (mirror injected): only site where the pristine file
                    // converts natively. Non-native revert sources are disclosed as clause-(a) exclusions.
                    if (nativeSet.Contains(res.Candidate.FileRelPath))
                    {
                        enumerated.Add(res.Candidate);
                        candidateContexts[res.Candidate] =
                            ContextFor(res.Candidate.FileRelPath);
                        minedOk++;
                    }
                    else
                    {
                        accounting.Record(RevertDisposition(project.ProjectName, fc, res.Candidate.FileRelPath,
                            ExclusionReason.NotNativeRegion,
                            $"clause (a): the reverted source file {res.Candidate.FileRelPath} did not convert natively in the pristine probe."));
                    }
                }
                else
                {
                    accounting.Record(RevertDisposition(project.ProjectName, fc,
                        fc.SourceFiles.FirstOrDefault() ?? "?", res.Exclusion!.Value, res.ExclusionDetail!));
                }
            }
            Console.WriteLine($"[{project.ProjectName}]   revert candidates buildable in a native region: {minedOk}");
        }

        var totalEnumerated = enumerated.Count; // honest denominator (minor: before Take/early-stop truncation)
        // MaxCandidatesPerProject <= 0 means UNBOUNDED, which is what gates A-1.5 pins for the
        // adjudication run. Before this, 0 meant `.Take(0)` — evaluate nothing — so the frozen
        // configuration would have evaluated zero candidates while registering a bar of 70.
        var candidates = ApplyCandidateCap(enumerated, options.MaxCandidatesPerProject);
        Console.WriteLine($"[{project.ProjectName}] Step 2/4: {totalEnumerated} candidate(s) enumerated; evaluating up to {candidates.Count}");

        int idx = 0;
        foreach (var candidate in candidates)
        {
            idx++;
            if (options.TargetEligiblePerProject > 0 && bundles.Count >= options.TargetEligiblePerProject)
            {
                Console.WriteLine($"[{project.ProjectName}]   reached target of {options.TargetEligiblePerProject} eligible; {candidates.Count - idx + 1} candidate(s) not evaluated");
                break;
            }
            Console.WriteLine($"[{project.ProjectName}]   candidate {idx}/{candidates.Count}: {candidate.FileRelPath} [{candidate.OperatorDescription}] L{candidate.Line}");
            var (verdict, bundle, addressability) = await EvaluateCandidateAsync(
                project,
                options,
                candidate,
                baseline,
                coverage.NativeFraction,
                workRoot,
                idx,
                candidateContexts[candidate]);
            accounting.Record(new CandidateDisposition
            {
                ProjectName = project.ProjectName,
                CandidateId = candidate.Id,
                FileRelPath = candidate.FileRelPath,
                Operator = candidate.Operator,
                Source = candidate.Source,
                Eligible = verdict.Eligible,
                Reason = verdict.Reason,
                Explanation = verdict.Explanation,
                Stratum = candidate.Stratum,
                ExpectedCheck = candidate.ExpectedCheck,
                AddressabilityProbed = addressability != null,
                AddressabilityDeterminable = addressability?.Determinable ?? false,
                VerificationAddressable = addressability?.Addressable ?? false,
                AddressabilityNote = addressability?.Note ?? "",
            });
            if (bundle != null) bundles.Add(bundle);
            Console.WriteLine($"[{project.ProjectName}]     -> {(verdict.Eligible ? "ELIGIBLE" : "excluded: " + verdict.Reason)}");
        }

        return new TaskGenProjectResult
        {
            ProjectName = project.ProjectName,
            NativeFraction = coverage.NativeFraction,
            Inconclusive = false,
            NativeSourceFiles = nativeFiles.Count,
            TotalConvertibleFiles = coverage.TotalConvertibleFiles,
            TotalEnumeratedCandidates = totalEnumerated,
            BaselineTestsPassed = baseline.Passed,
            Bundles = bundles,
            Accounting = accounting,
        };

        void AddCandidates(
            IReadOnlyList<ProjectFileParseContext> contexts,
            Func<ProjectFileParseContext, IEnumerable<MutationCandidate>>
                enumerate)
        {
            var existing = enumerated
                .Select(candidate =>
                    $"{candidate.FileRelPath}\0{candidate.Id}")
                .ToHashSet(StringComparer.Ordinal);
            foreach (var context in contexts)
            {
                foreach (var candidate in enumerate(context))
                {
                    var key =
                        $"{candidate.FileRelPath}\0{candidate.Id}";
                    if (!existing.Add(key))
                        continue;
                    enumerated.Add(candidate);
                    candidateContexts[candidate] = context;
                }
            }
        }
    }

    private async Task<(EligibilityVerdict, TaskBundle?, VerificationAddressability.Result?)> EvaluateCandidateAsync(
        RoundTripConfig project, TaskGenOptions options, MutationCandidate candidate,
        TestRunResult baseline, double nativeFraction, string workRoot, int idx,
        ProjectFileParseContext parseContext)
    {
        var stem = $"cand{idx}-{candidate.Operator}";

        // ===== Verification-addressability probe (expressible stratum, differential). =====
        // Independent of the test runs: convert the mutated file AND the clean original to Calor,
        // analyse both with the expected check family on, and confirm the check is INTRODUCED by the
        // mutation. Run up front so its outcome is recorded even for candidates excluded by a later
        // clause (the base-rate denominator stays honest).
        VerificationAddressability.Result? addressability = null;
        if (candidate.ExpectedCheck != null)
        {
            var cleanAbs = Path.Combine(project.OriginalProjectPath, candidate.FileRelPath);
            var cleanSource = File.Exists(cleanAbs) ? await File.ReadAllTextAsync(cleanAbs) : "";
            addressability = new VerificationAddressability(_pipeline)
                .Probe(
                    candidate.ExpectedCheck,
                    candidate.MutatedSource,
                    cleanSource,
                    candidate.FileRelPath,
                    project,
                    parseContext);
        }

        // ===== C# arm: idiomatic original + mutation, no conversion. =====
        var csDir = _pipeline.PrepareWorkingCopy(Clone(project, Path.Combine(workRoot, $"{stem}-csharp")));
        await File.WriteAllTextAsync(Path.Combine(csDir, candidate.FileRelPath), candidate.MutatedSource);
        var csTests = await _pipeline.RunTestsAsync(csDir, project); // builds + runs full suite

        // A mutation that does not COMPILE (no structured results) is an invalid candidate — a
        // distinct bucket from "compiles but has no covering test" (minor).
        if (csTests.Results.Count == 0 && csTests.ParseErrors.Count == 0 && csTests.ExitCode >= 0)
            return (Excluded(ExclusionReason.DidNotCompile,
                "the mutation did not compile / produced no test results on the C# arm — invalid candidate."), null, addressability);

        // An incomplete baseline or C# arm would silently shrink the covering set, and a covering test
        // missing from it could never be recognised as a visible-suite leak.
        var referenceGap = UnavailableEvidence("baseline", baseline) ?? UnavailableEvidence("C# arm", csTests);
        if (referenceGap != null)
            return (referenceGap, null, addressability);

        var covering = HeldOutExtraction.IdentifyCoveringTests(baseline, csTests);
        if (covering.Count == 0)
            return (Excluded(ExclusionReason.NoObservableDefect,
                "clause (b): the mutation compiles but breaks no previously-passing test — no observable defect."), null, addressability);

        var heldOut = HeldOutExtraction.ToHeldOut(covering);
        var coveringIds = covering.Select(c => c.Identity).ToHashSet();
        // Identity-keyed, NOT positional. `covering` is TRX document order — xUnit completion order
        // under parallelism — and the Calor arm's results come from a DIFFERENTLY-ordered run
        // (held-out-filtered vs full suite). Comparing covering[0] against the Calor arm's first
        // failure compared two arbitrary, independently-shuffled draws, so a candidate whose held-out
        // set spans several failure signatures could be admitted or rejected as ArmsDiverge at random
        // between identical runs. Measured: 4 of 26 candidates flipped verdict across two runs of the
        // same binary on the same corpus.
        var csFailureByIdentity = covering
            .Where(t => t.Outcome == "Failed")
            .GroupBy(t => t.Identity, StringComparer.Ordinal)
            .ToDictionary(g => g.Key,
                          g => EligibilityPredicate.NormalizeFailureSignature(g.First().ErrorMessage),
                          StringComparer.Ordinal);
        var csSignature = CanonicalSignature(csFailureByIdentity);
        var heldOutFilter = HeldOutExtraction.BuildHeldOutFilter(heldOut);

        // ===== Calor arm: mutate-then-convert the whole library, build+recover. =====
        var calorDir = _pipeline.PrepareWorkingCopy(Clone(project, Path.Combine(workRoot, $"{stem}-calor")));
        await File.WriteAllTextAsync(Path.Combine(calorDir, candidate.FileRelPath), candidate.MutatedSource);
        var report = new RoundTripReport { ProjectName = project.ProjectName };
        var calorResults = await _pipeline.ConvertAndReplaceAsync(calorDir, project, report);
        var calorBuild = await _pipeline.BuildProjectAsync(calorDir, project);
        if (!calorBuild.Succeeded)
        {
            await _pipeline.RecoverBuildAsync(calorDir, project, calorResults);
            calorBuild = await _pipeline.BuildProjectAsync(calorDir, project);
        }

        var mutatedResult = calorResults.FirstOrDefault(f => f.FilePath == candidate.FileRelPath)
            ?? new FileConversionResult { FilePath = candidate.FileRelPath, Status = FileStatus.ConversionFailed };

        string calorOutcome;
        string? calorSignature = null;
        if (!calorBuild.Succeeded)
        {
            calorOutcome = "BuildFailed";
        }
        else
        {
            var calorHeldOut = await _pipeline.RunTestsAsync(calorDir, Clone(project, null, heldOutFilter), noBuild: true);
            (calorOutcome, calorSignature, var heldOutGap) = ObserveHeldOut("held-out", calorHeldOut, heldOut);
            if (heldOutGap != null)
                return (heldOutGap, null, addressability);
        }

        // ===== Visible-filter round-trip guard (review residual-[C]): no oracle leak. =====
        // On the STILL-MUTATED Calor arm, actually run the VISIBLE suite (held-out excluded) and
        // assert no covering test survives present-and-failing. A custom [Theory/Fact(DisplayName=…)]
        // has an unrecoverable method FQN → its !~ term is garbage → it would stay visible and failing
        // (the agent would see the answer). Drop such candidates conservatively rather than leak.
        if (calorOutcome == "Failed")
        {
            var visibleFilter = HeldOutExtraction.BuildVisibleFilter(heldOut);
            if (!string.IsNullOrEmpty(visibleFilter))
            {
                var visibleRun = await _pipeline.RunTestsAsync(calorDir, Clone(project, null, visibleFilter), noBuild: true);
                var visibleExclusion = CheckVisibleSuite(visibleRun, coveringIds);
                if (visibleExclusion != null)
                    return (visibleExclusion, null, addressability);
            }
        }

        // ===== D-W4.3 attribution (bisect pattern, review [M]#2): swap in the UNMUTATED-CONVERTED file. =====
        // Replacing the mutated-converted file with the converter's output for the CLEAN original source
        // removes the mutation while KEEPING this file's conversion, so a same-file converter divergence is
        // NOT masked. Held-out passes ⇒ the mutation caused it (mutation-attributed, eligible). Held-out
        // still fails ⇒ the converter diverges on this file even without the mutation (converter-attributed).
        var attribution = AttributionOutcome.NotChecked;
        if (calorOutcome == "Failed")
        {
            var originalUnmutated = await File.ReadAllTextAsync(Path.Combine(project.OriginalProjectPath, candidate.FileRelPath));
            var attributionPath = Path.Combine(
                calorDir,
                candidate.FileRelPath);
            var contexts = await ProjectParseContextResolver.ResolveAsync(
                calorDir,
                project,
                [attributionPath],
                CancellationToken.None);
            if (!contexts.TryGetValue(
                    ProjectParseContextResolver.Canonicalize(attributionPath),
                    out var attributionResolution))
            {
                return (Excluded(
                    ExclusionReason.ConverterAttributed,
                    "the clean attribution conversion has no evaluated project parse context"),
                    null,
                    addressability);
            }
            var attributionContexts = attributionResolution switch
            {
                ResolvedProjectFileParseContext resolved =>
                    new[] { resolved.Context },
                AmbiguousProjectFileParseContext ambiguous =>
                    ambiguous.Contexts.ToArray(),
                _ => []
            };
            if (attributionContexts.Length == 0)
            {
                return (Excluded(
                    ExclusionReason.ConverterAttributed,
                    "the clean attribution conversion has no evaluated project parse context"),
                    null,
                    addressability);
            }
            var attributionMode =
                attributionContexts
                    .Select(context => PreprocessorStripper
                        .SelectActiveBranchLossy(
                            originalUnmutated,
                            context.ParseOptions)
                        .Source.Replace(
                            "\r\n",
                            "\n",
                            StringComparison.Ordinal))
                    .Distinct(StringComparer.Ordinal)
                    .Count() > 1
                    ? PreprocessorConversionMode.PreserveAllBranches
                    : PreprocessorConversionMode.SelectActiveBranchLossy;
            var attributionContext = attributionContexts[0];
            var unmutatedConverted = _pipeline.ConvertSourceToRoundTripCSharp(
                originalUnmutated,
                attributionPath,
                project,
                attributionContext,
                attributionMode);
            if (unmutatedConverted == null)
            {
                // The clean file does not convert-and-recompile here (it should, since the prefilter said
                // native) — cannot isolate soundly, so exclude conservatively as converter-attributed.
                attribution = AttributionOutcome.DivergentOtherFile;
            }
            else
            {
                await File.WriteAllTextAsync(Path.Combine(calorDir, candidate.FileRelPath), unmutatedConverted);
                var attrBuild = await _pipeline.BuildProjectAsync(calorDir, project);
                if (attrBuild.Succeeded)
                {
                    var attrRun = await _pipeline.RunTestsAsync(calorDir, Clone(project, null, heldOutFilter), noBuild: true);
                    var (attrOutcome, _, attributionGap) = ObserveHeldOut("attribution", attrRun, heldOut);
                    if (attributionGap != null)
                        return (attributionGap, null, addressability);
                    attribution = attrOutcome == "Failed" ? AttributionOutcome.DivergentOtherFile : AttributionOutcome.AttributedToMutation;
                }
                else
                {
                    // The unmutated-converted file breaks the build in-context ⇒ this file's conversion
                    // diverges independent of the mutation ⇒ converter-attributed exclusion.
                    attribution = AttributionOutcome.DivergentOtherFile;
                }
            }
        }

        var evidence = new EligibilityEvidence
        {
            MutatedFileResult = mutatedResult,
            HasCoveringTest = true,
            CSharpArmHeldOutOutcome = "Failed",
            CalorArmHeldOutOutcome = calorOutcome,
            CSharpArmFailureSignature = csSignature,
            CalorArmFailureSignature = calorSignature,
            Attribution = attribution,
            RequireIdenticalSignature = options.RequireIdenticalSignature,
            ExpectedCheck = candidate.ExpectedCheck,
            AddressabilityDeterminable = addressability?.Determinable ?? false,
            VerificationAddressable = addressability?.Addressable ?? false,
        };

        var verdict = EligibilityPredicate.Evaluate(evidence);
        if (!verdict.Eligible)
            return (verdict, null, addressability);

        var proof = new EligibilityProof
        {
            MutatedFileRelPath = candidate.FileRelPath,
            MutatedFileConvertedNative = mutatedResult.ConvertedNative,
            MutatedFileLossCount = mutatedResult.LossCount,
            MutatedFileStatus = mutatedResult.Status.ToString(),
            CSharpArmHeldOutOutcome = "Failed",
            CalorArmHeldOutOutcome = calorOutcome,
            CSharpArmFailureSignature = csSignature,
            CalorArmFailureSignature = calorSignature,
            AttributionOutcome = attribution.ToString(),
            ProjectNativeFraction = nativeFraction,
            Stratum = candidate.Stratum.ToString(),
            VerificationCheckFired = addressability?.Addressable == true ? candidate.ExpectedCheck : null,
            AddressabilityNote = addressability?.Note ?? "",
        };

        // Build a FRESH canonical Calor arm for the bundle (the eval copy was perturbed by attribution).
        var bundle = await WriteBundleAsync(project, options, candidate, heldOut, covering[0], proof, csDir, workRoot, stem);
        return (verdict, bundle, addressability);
    }

    private async Task<TaskBundle> WriteBundleAsync(
        RoundTripConfig project, TaskGenOptions options, MutationCandidate candidate,
        List<HeldOutTest> heldOut, TestResult coveringSample, EligibilityProof proof,
        string csDir, string workRoot, string stem)
    {
        // Fresh canonical Calor arm = clean copy + mutation + one conversion pass + build/recover.
        var armDir = _pipeline.PrepareWorkingCopy(Clone(project, Path.Combine(workRoot, $"{stem}-calorarm")));
        await File.WriteAllTextAsync(Path.Combine(armDir, candidate.FileRelPath), candidate.MutatedSource);
        var armResults = await _pipeline.ConvertAndReplaceAsync(armDir, project, new RoundTripReport { ProjectName = project.ProjectName });
        var armBuild = await _pipeline.BuildProjectAsync(armDir, project);
        if (!armBuild.Succeeded)
            await _pipeline.RecoverBuildAsync(armDir, project, armResults);

        var taskId = $"{project.ProjectName.ToLowerInvariant()}-{candidate.Source.ToString().ToLowerInvariant()}-{stem}".Replace(' ', '-');
        var bundleDir = Path.Combine(options.OutputDir, "bundles", taskId);
        var csArm = Path.Combine(bundleDir, "csharp-arm");
        var calorArm = Path.Combine(bundleDir, "calor-arm");
        CopySourceTree(csDir, csArm);
        CopySourceTree(armDir, calorArm);

        var provenance = new TaskProvenance
        {
            Source = candidate.Source,
            Operator = candidate.Operator,
            OperatorDescription = candidate.OperatorDescription,
            MutatedFileRelPath = candidate.FileRelPath,
            Line = candidate.Line,
            Column = candidate.Column,
            OriginalSnippet = candidate.OriginalSnippet,
            MutatedSnippet = candidate.MutatedSnippet,
            RevertedCommit = candidate.RevertedCommit,
            RevertedCommitSubject = candidate.RevertedCommitSubject,
            NativeEligibility = proof,
        };

        var bundle = new TaskBundle
        {
            TaskId = taskId,
            ProjectName = project.ProjectName,
            Provenance = provenance,
            CSharpArmDir = csArm,
            CalorArmDir = calorArm,
            HeldOut = heldOut,
            VisibleTestFilter = HeldOutExtraction.BuildVisibleFilter(heldOut),
            RegressionNetProject = project.SolutionOrProjectFile,
            FailingBehavior = HeldOutExtraction.SynthesizeFailingBehavior(coveringSample),
            EligibilityProof = proof,
        };

        await File.WriteAllTextAsync(Path.Combine(bundleDir, "provenance.json"), TaskGenReportWriter.Serialize(bundle));
        await File.WriteAllTextAsync(Path.Combine(bundleDir, "README.md"), TaskGenReportWriter.BundleReadme(bundle));
        return bundle;
    }

    private static EligibilityVerdict? UnavailableEvidence(string phase, TestRunResult run) =>
        run.DescribeUnavailableEvidence() is { } why
            ? Excluded(ExclusionReason.TestEvidenceUnavailable, $"{phase} test phase: {why}; no conclusion can be drawn.")
            : null;

    /// <summary>The exclusion implied by the visible-suite run, or null when it completed without a leak.</summary>
    internal static EligibilityVerdict? CheckVisibleSuite(TestRunResult visibleRun, IEnumerable<string> coveringIds)
    {
        if (UnavailableEvidence("visible-suite", visibleRun) is { } unavailable)
            return unavailable;
        return HeldOutExtraction.VisibleSuiteLeaks(visibleRun, coveringIds)
            ? Excluded(ExclusionReason.HeldOutFilterLeak,
                "the visible-suite filter does not exclude a covering test (unrecoverable method FQN, e.g. a custom DisplayName) — "
                + "it would remain visible and failing (oracle leak); dropped rather than shipping a leaking bundle.")
            : null;
    }

    /// <summary>
    /// The held-out outcome of one phase: "Failed" when any held-out test failed, "Passed" only when
    /// every held-out method was seen passing. Anything less is returned as an exclusion.
    /// </summary>
    internal static (string Outcome, string? Signature, EligibilityVerdict? Unavailable) ObserveHeldOut(
        string phase, TestRunResult run, List<HeldOutTest> heldOut)
    {
        if (UnavailableEvidence(phase, run) is { } unavailable)
            return ("NotRun", null, unavailable);

        // Match by fully-qualified METHOD name (theory-safe): all rows of a held-out theory count.
        var filterNames = heldOut
            .Select(h => string.IsNullOrEmpty(h.FilterName) ? HeldOutExtraction.MethodFqn(h.TestName, h.ClassName) : h.FilterName)
            .ToHashSet(StringComparer.Ordinal);
        var considered = run.Results
            .Where(t => filterNames.Contains(HeldOutExtraction.MethodFqn(t.TestName, t.ClassName)))
            .ToList();

        // NEVER attribute an unrelated failure in the filtered run to the held-out test (review [M]#3):
        // only results of the held-out methods are considered.
        var failedByIdentity = considered
            .Where(t => t.Outcome == "Failed")
            .GroupBy(t => t.Identity, StringComparer.Ordinal)
            .ToDictionary(g => g.Key,
                          g => EligibilityPredicate.NormalizeFailureSignature(g.First().ErrorMessage),
                          StringComparer.Ordinal);

        if (failedByIdentity.Count > 0)
            return ("Failed", CanonicalSignature(failedByIdentity), null);

        var passedMethods = considered
            .Where(t => t.Outcome == "Passed")
            .Select(t => HeldOutExtraction.MethodFqn(t.TestName, t.ClassName))
            .ToHashSet(StringComparer.Ordinal);
        return passedMethods.SetEquals(filterNames)
            ? ("Passed", null, null)
            : ("NotRun", null, Excluded(ExclusionReason.TestEvidenceUnavailable,
                $"{phase} test phase: {filterNames.Count - passedMethods.Count} of {filterNames.Count} held-out method(s) "
                + "neither passed nor failed (not selected or skipped); no conclusion can be drawn."));
    }

    /// <summary>
    /// The deterministic representative of a failing set: the signature of the failure whose test
    /// Identity sorts first. Both arms pick by the same rule over the same identity space, so the
    /// comparison is like-for-like and stable across runs, instead of comparing whichever failure each
    /// arm's runner happened to report first.
    /// </summary>
    public static string? CanonicalSignature(IReadOnlyDictionary<string, string?> failureByIdentity)
    {
        if (failureByIdentity.Count == 0) return null;
        var key = failureByIdentity.Keys.OrderBy(k => k, StringComparer.Ordinal).First();
        return failureByIdentity[key];
    }

    private static EligibilityVerdict Excluded(ExclusionReason reason, string explanation) =>
        new() { Eligible = false, Reason = reason, Explanation = explanation };

    /// <summary>A supply-side (pre-build) disposition for a revert candidate that never reached evaluation.</summary>
    private static CandidateDisposition RevertDisposition(
        string projectName, FixCommit fc, string fileRelPath, ExclusionReason reason, string explanation) => new()
    {
        ProjectName = projectName,
        CandidateId = $"revert-{fc.Sha[..Math.Min(8, fc.Sha.Length)]}",
        FileRelPath = fileRelPath,
        Operator = MutationOperatorKind.Revert,
        Source = MutationSource.RevertBugfix,
        Eligible = false,
        Reason = reason,
        Explanation = explanation,
    };

    /// <summary>
    /// Order candidates deterministically and apply the per-project cap. <b>A cap of 0 or less means
    /// UNBOUNDED</b>, which is what gates A-1.5 pins for the adjudication run — passing it straight to
    /// <c>Take</c> would mean "evaluate nothing" and make the frozen M-S3 bar unreachable at its own
    /// frozen configuration.
    /// </summary>
    public static List<MutationCandidate> ApplyCandidateCap(
        IEnumerable<MutationCandidate> enumerated, int maxPerProject)
    {
        var ordered = enumerated
            .OrderBy(c => c.FileRelPath, StringComparer.Ordinal)
            .ThenBy(c => c.Line).ThenBy(c => c.Column);
        return (maxPerProject > 0 ? ordered.Take(maxPerProject) : ordered).ToList();
    }

    internal static RoundTripConfig Clone(RoundTripConfig c, string? workDir, string? testFilter = null) => new()
    {
        ProjectName = c.ProjectName,
        OriginalProjectPath = c.OriginalProjectPath,
        LibrarySourceRelativePath = c.LibrarySourceRelativePath,
        SolutionOrProjectFile = c.SolutionOrProjectFile,
        ParseContextProjectFile = c.ParseContextProjectFile,
        WorkingDirectory = workDir,
        ExcludePatterns = c.ExcludePatterns,
        DotnetPath = c.DotnetPath,
        TargetFramework = c.TargetFramework,
        Configuration = c.Configuration,
        ExtraBuildProperties = c.ExtraBuildProperties,
        LooseDirectoryMode = c.LooseDirectoryMode,
        TestTimeout = c.TestTimeout,
        BuildTimeout = c.BuildTimeout,
        TestFilter = testFilter,
    };

    private static void CopySourceTree(string source, string dest)
    {
        Directory.CreateDirectory(dest);
        foreach (var file in Directory.GetFiles(source))
        {
            var name = Path.GetFileName(file);
            if (string.Equals(name, ".git", StringComparison.Ordinal)) continue;
            File.Copy(file, Path.Combine(dest, name), overwrite: true);
        }
        foreach (var dir in Directory.GetDirectories(source))
        {
            var name = Path.GetFileName(dir);
            if (name is "bin" or "obj" or ".git" or ".vs" or ".idea" or "TestResults") continue;
            CopySourceTree(dir, Path.Combine(dest, name));
        }
    }
}
