using System.Text.Json;
using System.Text.Json.Serialization;
using Calor.Compiler.Diagnostics;
using Calor.Compiler.Verification;
using Calor.Compiler.Verification.Z3;
using Calor.Compiler.Verification.Z3.Cache;

namespace Calor.Compiler.Mcp.Tools;

/// <summary>
/// MCP tool for verifying Calor contracts with Z3 SMT solver.
/// </summary>
public sealed class VerifyTool : McpToolBase
{
    public override string Name => "calor_verify";

    public override string Description =>
        "Verify Calor contracts using Z3 SMT solver. Returns verification results with counterexamples for failed contracts.";

    public override McpToolAnnotations? Annotations => new() { ReadOnlyHint = true, IdempotentHint = true };


    protected override string GetInputSchemaJson() => """
        {
            "type": "object",
            "properties": {
                "implicitSystem": { "type": "boolean", "default": true, "description": "System-only compilation context; false selects standalone validation." },
                "source": {
                    "type": "string",
                    "description": "Calor source code to verify"
                },
                "timeout": {
                    "type": "integer",
                    "default": 5000,
                    "description": "Z3 solver timeout per contract in milliseconds"
                }
            },
            "required": ["source"]
        ,

        "additionalProperties": false

        }
        """;

    public override Task<McpToolResult> ExecuteAsync(JsonElement? arguments, CancellationToken cancellationToken = default)
    {
        var source = GetString(arguments, "source");
        if (string.IsNullOrEmpty(source))
        {
            return Task.FromResult(McpToolResult.Error("Missing required parameter: source"));
        }

        var timeout = GetInt(arguments, "timeout", 5000);
        if (timeout <= 0) timeout = 5000;

        try
        {
            var diagnostics = new DiagnosticBag();
            var options = new CompilationOptions
            {
                IncludeImplicitSystemUsing = GetBool(arguments, "implicitSystem", true),
                VerifyContracts = true,
                VerificationTimeoutMs = (uint)timeout,
                VerificationCacheOptions = new VerificationCacheOptions { Enabled = false },
                CancellationToken = cancellationToken
            };

            var result = Program.Compile(source, "mcp-verify.calr", options);

            var verificationResults = options.VerificationResults;
            var summary = verificationResults?.GetSummary() ?? new VerificationSummary(0, 0, 0, 0, 0);

            var functions = new List<FunctionVerificationOutput>();
            var proofStatusCounts = new ProofStatusCountsOutput();
            if (verificationResults != null)
            {
                foreach (var funcResult in verificationResults.Functions)
                {
                    var contracts = new List<ContractVerificationOutput>();

                    for (var i = 0; i < funcResult.PreconditionResults.Count; i++)
                    {
                        contracts.Add(BuildContractOutput("precondition", i, funcResult.PreconditionResults[i], proofStatusCounts));
                    }

                    for (var i = 0; i < funcResult.PostconditionResults.Count; i++)
                    {
                        contracts.Add(BuildContractOutput("postcondition", i, funcResult.PostconditionResults[i], proofStatusCounts,
                            funcResult.LoopPreservationResults.Count > 0 ? DiagnosticCode.LoopExitRefuted : null));
                    }
                    for (var i = 0; i < funcResult.LoopInvariantResults.Count; i++)
                    {
                        contracts.Add(BuildContractOutput(funcResult.LoopInvariantKind, i, funcResult.LoopInvariantResults[i],
                            proofStatusCounts, DiagnosticCode.LoopEntryRefuted));
                    }
                    for (var i = 0; i < funcResult.LoopPreservationResults.Count; i++)
                    {
                        contracts.Add(BuildContractOutput("loop-preservation", i, funcResult.LoopPreservationResults[i],
                            proofStatusCounts, DiagnosticCode.LoopPreservationRefuted));
                    }

                    functions.Add(new FunctionVerificationOutput
                    {
                        FunctionId = funcResult.FunctionId,
                        FunctionName = funcResult.FunctionName,
                        Contracts = contracts
                    });
                }
            }

            var output = new VerifyToolOutput
            {
                Success = !result.HasErrors && summary.Disproven == 0,
                Summary = new VerificationSummaryOutput
                {
                    Total = summary.Total,
                    Proven = summary.Proven,
                    Unproven = summary.Unproven,
                    Disproven = summary.Disproven,
                    Unsupported = summary.Unsupported,
                    Skipped = summary.Skipped,
                    ProofStatusCounts = proofStatusCounts
                },
                Functions = functions,
                CompilationErrors = result.Diagnostics.Errors.Select(d => d.Message).ToList()
            };

            return Task.FromResult(McpToolResult.Json(output, isError: !output.Success));
        }
        catch (Exception ex)
        {
            return Task.FromResult(McpToolResult.Error($"Verification failed: {ex.Message}"));
        }
    }

    /// <summary>
    /// Projects one contract result onto the five-status envelope vocabulary
    /// (proven|refuted|unknown|timeout|unsupported) while keeping the legacy
    /// enum name, and tallies the five-status counts for the summary.
    /// </summary>
    internal static ContractVerificationOutput BuildContractOutput(
        string type, int index, Verification.Z3.ContractVerificationResult r, ProofStatusCountsOutput counts,
        string? refutationCode = null)
    {
        var outcome = r.EffectiveOutcome;
        counts.Increment(outcome.Status);

        return new ContractVerificationOutput(outcome)
        {
            Type = type,
            Index = index,
            Status = outcome.StatusName,
            DiagnosticCode = outcome.Status == ProofStatus.Refuted ? refutationCode : null,
            LegacyStatus = r.Status.ToString().ToLowerInvariant(),
            Reason = outcome.Reason,
            Counterexample = outcome.Counterexample == null
                ? null
                : new EnvelopeCounterexample
                {
                    Rendered = outcome.Counterexample.Render(),
                    Bindings = outcome.Counterexample.Bindings
                        .Select(b => new EnvelopeBinding { Name = b.Name, Value = b.Value })
                        .ToList()
                }
        };
    }

    private sealed class VerifyToolOutput
    {
        [JsonPropertyName("success")]
        public bool Success { get; init; }

        [JsonPropertyName("summary")]
        public required VerificationSummaryOutput Summary { get; init; }

        [JsonPropertyName("functions")]
        public required List<FunctionVerificationOutput> Functions { get; init; }

        [JsonPropertyName("compilationErrors")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public List<string>? CompilationErrors { get; init; }
    }

    private sealed class VerificationSummaryOutput
    {
        [JsonPropertyName("total")]
        public int Total { get; init; }

        [JsonPropertyName("proven")]
        public int Proven { get; init; }

        [JsonPropertyName("unproven")]
        public int Unproven { get; init; }

        [JsonPropertyName("disproven")]
        public int Disproven { get; init; }

        [JsonPropertyName("unsupported")]
        public int Unsupported { get; init; }

        [JsonPropertyName("skipped")]
        public int Skipped { get; init; }

        /// <summary>Choke-point status counts (envelope schema 2.0 seven-status vocabulary) alongside the legacy counts.</summary>
        [JsonPropertyName("proofStatusCounts")]
        public required ProofStatusCountsOutput ProofStatusCounts { get; init; }
    }

    internal sealed class ProofStatusCountsOutput
    {
        [JsonPropertyName("proven")]
        public int Proven { get; private set; }

        [JsonPropertyName("refuted")]
        public int Refuted { get; private set; }

        [JsonPropertyName("assumed")]
        public int Assumed { get; private set; }

        [JsonPropertyName("unknown")]
        public int Unknown { get; private set; }

        [JsonPropertyName("timeout")]
        public int Timeout { get; private set; }

        [JsonPropertyName("unsupported")]
        public int Unsupported { get; private set; }

        [JsonPropertyName("unavailable")]
        public int Unavailable { get; private set; }

        public void Increment(ProofStatus status)
        {
            switch (status)
            {
                case ProofStatus.Proven: Proven++; break;
                case ProofStatus.Refuted: Refuted++; break;
                case ProofStatus.Assumed: Assumed++; break;
                case ProofStatus.Timeout: Timeout++; break;
                case ProofStatus.Unsupported: Unsupported++; break;
                case ProofStatus.Unavailable: Unavailable++; break;
                default: Unknown++; break;
            }
        }
    }

    private sealed class FunctionVerificationOutput
    {
        [JsonPropertyName("functionId")]
        public required string FunctionId { get; init; }

        [JsonPropertyName("functionName")]
        public required string FunctionName { get; init; }

        [JsonPropertyName("contracts")]
        public required List<ContractVerificationOutput> Contracts { get; init; }
    }

    internal sealed class ContractVerificationOutput(ProofOutcome outcome) : ProofModelOutput(outcome)
    {
        [JsonPropertyName("type")]
        public required string Type { get; init; }

        [JsonPropertyName("index")]
        public int Index { get; init; }

        /// <summary>Five-status wire name: proven|refuted|unknown|timeout|unsupported.</summary>
        [JsonPropertyName("status")]
        public required string Status { get; init; }

        /// <summary>Legacy ContractVerificationStatus name (proven|unproven|disproven|unsupported|skipped).</summary>
        [JsonPropertyName("legacyStatus")]
        public required string LegacyStatus { get; init; }

        [JsonPropertyName("reason")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? Reason { get; init; }

        [JsonPropertyName("diagnosticCode")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public string? DiagnosticCode { get; init; }

        /// <summary>Structured counterexample (envelope schema v1.1 shape).</summary>
        [JsonPropertyName("counterexample")]
        [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
        public EnvelopeCounterexample? Counterexample { get; init; }
    }
}
