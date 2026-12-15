using Calor.Compiler.Analysis;
using Xunit;

namespace Calor.Compiler.Tests;

public class MigrationAnalyzerTests
{
    private readonly MigrationAnalyzer _analyzer = new();

    #region Contract Potential Detection

    [Fact]
    public void AnalyzeSource_ArgumentNullException_DetectsContractPattern()
    {
        var source = """
            public class Service
            {
                public void Process(string input)
                {
                    if (input == null)
                        throw new ArgumentNullException(nameof(input));
                }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.False(result.WasSkipped);
        Assert.True(result.Dimensions[ScoreDimension.ContractPotential].PatternCount > 0);
    }

    [Fact]
    public void AnalyzeSource_ArgumentException_DetectsContractPattern()
    {
        var source = """
            public class Validator
            {
                public void Validate(int value)
                {
                    if (value < 0)
                        throw new ArgumentOutOfRangeException(nameof(value));
                }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.True(result.Dimensions[ScoreDimension.ContractPotential].PatternCount > 0);
    }

    #endregion

    #region Effect Potential Detection

    [Fact]
    public void AnalyzeSource_FileOperations_DetectsEffectPattern()
    {
        var source = """
            using System.IO;
            public class FileService
            {
                public string Read(string path)
                {
                    return File.ReadAllText(path);
                }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.True(result.Dimensions[ScoreDimension.EffectPotential].PatternCount > 0);
    }

    [Fact]
    public void AnalyzeSource_ConsoleOutput_DetectsEffectPattern()
    {
        var source = """
            public class Logger
            {
                public void Log(string message)
                {
                    Console.WriteLine(message);
                }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.True(result.Dimensions[ScoreDimension.EffectPotential].PatternCount > 0);
    }

    [Fact]
    public void AnalyzeSource_DatabaseCall_DetectsEffectPattern()
    {
        var source = """
            public class Repository
            {
                public void Save()
                {
                    _context.SaveChanges();
                }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.True(result.Dimensions[ScoreDimension.EffectPotential].PatternCount > 0);
    }

    #endregion

    #region Null Safety Detection

    [Fact]
    public void AnalyzeSource_NullableType_DetectsNullSafetyPattern()
    {
        var source = """
            public class Service
            {
                public string? Name { get; set; }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.True(result.Dimensions[ScoreDimension.NullSafetyPotential].PatternCount > 0);
    }

    [Fact]
    public void AnalyzeSource_NullCheck_DetectsNullSafetyPattern()
    {
        var source = """
            public class Service
            {
                public bool IsValid(object obj)
                {
                    return obj != null;
                }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.True(result.Dimensions[ScoreDimension.NullSafetyPotential].PatternCount > 0);
    }

    [Fact]
    public void AnalyzeSource_NullCoalescing_DetectsNullSafetyPattern()
    {
        var source = """
            public class Service
            {
                public string GetName(string? input)
                {
                    return input ?? "default";
                }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.True(result.Dimensions[ScoreDimension.NullSafetyPotential].PatternCount >= 2); // nullable + ??
    }

    [Fact]
    public void AnalyzeSource_ConditionalAccess_DetectsNullSafetyPattern()
    {
        var source = """
            public class Service
            {
                public int? GetLength(string? input)
                {
                    return input?.Length;
                }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.True(result.Dimensions[ScoreDimension.NullSafetyPotential].PatternCount >= 2); // nullable + ?.
    }

    [Fact]
    public void AnalyzeSource_IsNullPattern_DetectsNullSafetyPattern()
    {
        var source = """
            public class Service
            {
                public bool Check(object? obj)
                {
                    return obj is null;
                }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.True(result.Dimensions[ScoreDimension.NullSafetyPotential].PatternCount > 0);
    }

    #endregion

    #region Error Handling Detection

    [Fact]
    public void AnalyzeSource_TryCatch_DetectsErrorHandlingPattern()
    {
        var source = """
            public class Service
            {
                public void Process()
                {
                    try
                    {
                        DoWork();
                    }
                    catch (Exception ex)
                    {
                        Log(ex);
                    }
                }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.True(result.Dimensions[ScoreDimension.ErrorHandlingPotential].PatternCount > 0);
    }

    [Fact]
    public void AnalyzeSource_ThrowStatement_DetectsErrorHandlingPattern()
    {
        var source = """
            public class Service
            {
                public void Fail()
                {
                    throw new InvalidOperationException("Error");
                }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.True(result.Dimensions[ScoreDimension.ErrorHandlingPotential].PatternCount > 0);
    }

    [Fact]
    public void AnalyzeSource_MultipleCatchBlocks_CountsAll()
    {
        var source = """
            public class Service
            {
                public void Process()
                {
                    try { }
                    catch (ArgumentException) { }
                    catch (InvalidOperationException) { }
                    catch (Exception) { }
                }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        // Should count try + 3 catches = 4
        Assert.True(result.Dimensions[ScoreDimension.ErrorHandlingPotential].PatternCount >= 4);
    }

    #endregion

    #region Pattern Matching Detection

    [Fact]
    public void AnalyzeSource_SwitchStatement_DetectsPatternMatchingPattern()
    {
        var source = """
            public class Service
            {
                public string GetDay(int day)
                {
                    switch (day)
                    {
                        case 1: return "Monday";
                        case 2: return "Tuesday";
                        default: return "Unknown";
                    }
                }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.True(result.Dimensions[ScoreDimension.PatternMatchPotential].PatternCount > 0);
    }

    [Fact]
    public void AnalyzeSource_SwitchExpression_DetectsPatternMatchingPattern()
    {
        var source = """
            public class Service
            {
                public string GetDay(int day) => day switch
                {
                    1 => "Monday",
                    2 => "Tuesday",
                    _ => "Unknown"
                };
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.True(result.Dimensions[ScoreDimension.PatternMatchPotential].PatternCount > 0);
    }

    #endregion

    #region API Complexity Detection

    [Fact]
    public void AnalyzeSource_UndocumentedPublicMethod_DetectsApiComplexity()
    {
        var source = """
            public class Service
            {
                public void Process() { }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        // Public method + public class = 2 undocumented public members
        Assert.True(result.Dimensions[ScoreDimension.ApiComplexityPotential].PatternCount >= 1);
    }

    [Fact]
    public void AnalyzeSource_DocumentedPublicMethod_DoesNotCountAsUndocumented()
    {
        var source = """
            public class Service
            {
                /// <summary>Processes data.</summary>
                public void Process() { }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        // Only the class is undocumented
        var apiScore = result.Dimensions[ScoreDimension.ApiComplexityPotential];
        Assert.True(apiScore.PatternCount <= 1); // Only undocumented class
    }

    #endregion

    #region Score Calculation

    [Fact]
    public void AnalyzeSource_EmptyClass_HasLowScore()
    {
        var source = """
            public class Empty { }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        // Empty class has API complexity (undocumented public) but little else
        // Weight of ApiComplexityPotential is 15%, so max score from that alone is ~15
        Assert.True(result.TotalScore <= 25, $"Expected score <= 25 but got {result.TotalScore}");
        Assert.Equal(MigrationPriority.Low, result.Priority);
    }

    [Fact]
    public void AnalyzeSource_ComplexClass_HasHigherScore()
    {
        var source = """
            public class ComplexService
            {
                public string? Name { get; set; }

                public void Process(string input)
                {
                    if (input == null)
                        throw new ArgumentNullException(nameof(input));

                    try
                    {
                        Console.WriteLine(input);
                        File.WriteAllText("log.txt", input ?? "empty");
                    }
                    catch (Exception ex)
                    {
                        throw;
                    }
                }

                public string GetStatus(int code) => code switch
                {
                    200 => "OK",
                    404 => "Not Found",
                    _ => "Unknown"
                };
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        // Should have patterns in multiple dimensions
        Assert.True(result.Dimensions[ScoreDimension.NullSafetyPotential].PatternCount > 0);
        Assert.True(result.Dimensions[ScoreDimension.ErrorHandlingPotential].PatternCount > 0);
        Assert.True(result.Dimensions[ScoreDimension.EffectPotential].PatternCount > 0);
        Assert.True(result.Dimensions[ScoreDimension.PatternMatchPotential].PatternCount > 0);
    }

    #endregion

    #region Priority Bands

    [Theory]
    [InlineData(0, MigrationPriority.Low)]
    [InlineData(25, MigrationPriority.Low)]
    [InlineData(26, MigrationPriority.Medium)]
    [InlineData(50, MigrationPriority.Medium)]
    [InlineData(51, MigrationPriority.High)]
    [InlineData(75, MigrationPriority.High)]
    [InlineData(76, MigrationPriority.Critical)]
    [InlineData(100, MigrationPriority.Critical)]
    public void GetPriority_ReturnsCorrectBand(double score, MigrationPriority expected)
    {
        var priority = FileMigrationScore.GetPriority(score);
        Assert.Equal(expected, priority);
    }

    #endregion

    #region File Skipping

    [Theory]
    [InlineData("test.g.cs", true)]
    [InlineData("test.generated.cs", true)]
    [InlineData("Form1.Designer.cs", true)]
    [InlineData("test.cs", false)]
    [InlineData("MyService.cs", false)]
    public async Task AnalyzeFileAsync_SkipsGeneratedFiles(string fileName, bool shouldSkip)
    {
        // Create a temp file
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(tempDir);
        var filePath = Path.Combine(tempDir, fileName);

        try
        {
            await File.WriteAllTextAsync(filePath, "public class Test { }");

            var result = await _analyzer.AnalyzeFileAsync(filePath);

            Assert.Equal(shouldSkip, result.WasSkipped);
            if (shouldSkip)
            {
                Assert.Equal("Generated file", result.SkipReason);
            }
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    #endregion

    #region Directory Analysis

    [Fact]
    public async Task AnalyzeDirectoryAsync_AnalyzesAllCSharpFiles()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        Directory.CreateDirectory(tempDir);

        try
        {
            // Create test files
            await File.WriteAllTextAsync(
                Path.Combine(tempDir, "Service1.cs"),
                "public class Service1 { public void Do() { } }");
            await File.WriteAllTextAsync(
                Path.Combine(tempDir, "Service2.cs"),
                "public class Service2 { public void Do() { } }");

            var result = await _analyzer.AnalyzeDirectoryAsync(tempDir);

            Assert.Equal(2, result.TotalFilesAnalyzed);
            Assert.Equal(tempDir, result.RootPath);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task AnalyzeDirectoryAsync_SkipsObjDirectory()
    {
        var tempDir = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString());
        var objDir = Path.Combine(tempDir, "obj");
        Directory.CreateDirectory(objDir);

        try
        {
            await File.WriteAllTextAsync(
                Path.Combine(tempDir, "Service.cs"),
                "public class Service { }");
            await File.WriteAllTextAsync(
                Path.Combine(objDir, "Generated.cs"),
                "public class Generated { }");

            var result = await _analyzer.AnalyzeDirectoryAsync(tempDir);

            Assert.Equal(1, result.TotalFilesAnalyzed);
        }
        finally
        {
            Directory.Delete(tempDir, true);
        }
    }

    [Fact]
    public async Task AnalyzeDirectoryAsync_ThrowsForNonexistentDirectory()
    {
        await Assert.ThrowsAsync<DirectoryNotFoundException>(
            () => _analyzer.AnalyzeDirectoryAsync("/nonexistent/path"));
    }

    #endregion

    #region Project Analysis Result

    [Fact]
    public void ProjectAnalysisResult_CalculatesAverageScore()
    {
        var result = new ProjectAnalysisResult
        {
            RootPath = "/test",
            Files = new List<FileMigrationScore>
            {
                new() { FilePath = "a.cs", RelativePath = "a.cs", TotalScore = 30, Priority = MigrationPriority.Medium },
                new() { FilePath = "b.cs", RelativePath = "b.cs", TotalScore = 50, Priority = MigrationPriority.Medium },
                new() { FilePath = "c.cs", RelativePath = "c.cs", TotalScore = 70, Priority = MigrationPriority.High }
            }
        };

        Assert.Equal(50, result.AverageScore);
    }

    [Fact]
    public void ProjectAnalysisResult_HasHighPriorityFiles_WhenHighExists()
    {
        var result = new ProjectAnalysisResult
        {
            RootPath = "/test",
            Files = new List<FileMigrationScore>
            {
                new() { FilePath = "a.cs", RelativePath = "a.cs", TotalScore = 30, Priority = MigrationPriority.Medium },
                new() { FilePath = "b.cs", RelativePath = "b.cs", TotalScore = 60, Priority = MigrationPriority.High }
            }
        };

        Assert.True(result.HasHighPriorityFiles);
    }

    [Fact]
    public void ProjectAnalysisResult_HasHighPriorityFiles_WhenCriticalExists()
    {
        var result = new ProjectAnalysisResult
        {
            RootPath = "/test",
            Files = new List<FileMigrationScore>
            {
                new() { FilePath = "a.cs", RelativePath = "a.cs", TotalScore = 30, Priority = MigrationPriority.Medium },
                new() { FilePath = "b.cs", RelativePath = "b.cs", TotalScore = 80, Priority = MigrationPriority.Critical }
            }
        };

        Assert.True(result.HasHighPriorityFiles);
    }

    [Fact]
    public void ProjectAnalysisResult_NoHighPriorityFiles_WhenAllLowOrMedium()
    {
        var result = new ProjectAnalysisResult
        {
            RootPath = "/test",
            Files = new List<FileMigrationScore>
            {
                new() { FilePath = "a.cs", RelativePath = "a.cs", TotalScore = 10, Priority = MigrationPriority.Low },
                new() { FilePath = "b.cs", RelativePath = "b.cs", TotalScore = 40, Priority = MigrationPriority.Medium }
            }
        };

        Assert.False(result.HasHighPriorityFiles);
    }

    [Fact]
    public void ProjectAnalysisResult_GetTopFiles_ReturnsOrderedByScore()
    {
        var result = new ProjectAnalysisResult
        {
            RootPath = "/test",
            Files = new List<FileMigrationScore>
            {
                new() { FilePath = "low.cs", RelativePath = "low.cs", TotalScore = 10, Priority = MigrationPriority.Low },
                new() { FilePath = "high.cs", RelativePath = "high.cs", TotalScore = 90, Priority = MigrationPriority.Critical },
                new() { FilePath = "med.cs", RelativePath = "med.cs", TotalScore = 50, Priority = MigrationPriority.Medium }
            }
        };

        var top = result.GetTopFiles(2).ToList();

        Assert.Equal(2, top.Count);
        Assert.Equal("high.cs", top[0].RelativePath);
        Assert.Equal("med.cs", top[1].RelativePath);
    }

    #endregion

    #region Dimension Weights

    [Theory]
    [InlineData(ScoreDimension.ContractPotential, 0.18)]
    [InlineData(ScoreDimension.EffectPotential, 0.13)]
    [InlineData(ScoreDimension.NullSafetyPotential, 0.18)]
    [InlineData(ScoreDimension.ErrorHandlingPotential, 0.18)]
    [InlineData(ScoreDimension.PatternMatchPotential, 0.08)]
    [InlineData(ScoreDimension.ApiComplexityPotential, 0.13)]
    [InlineData(ScoreDimension.AsyncPotential, 0.06)]
    [InlineData(ScoreDimension.LinqPotential, 0.06)]
    public void DimensionScore_GetWeight_ReturnsCorrectWeight(ScoreDimension dimension, double expected)
    {
        Assert.Equal(expected, DimensionScore.GetWeight(dimension));
    }

    [Fact]
    public void DimensionWeights_SumToOne()
    {
        var totalWeight = Enum.GetValues<ScoreDimension>()
            .Sum(d => DimensionScore.GetWeight(d));

        Assert.Equal(1.0, totalWeight, precision: 2);
    }

    #endregion

    #region Unsupported Constructs Detection

    [Fact]
    public void AnalyzeSource_SwitchExpression_NowSupported()
    {
        var source = """
            public class Service
            {
                public string GetDay(int day) => day switch
                {
                    1 => "Monday",
                    2 => "Tuesday",
                    _ => "Unknown"
                };
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        // Switch expressions are now supported - they should NOT appear in unsupported constructs
        Assert.DoesNotContain(result.UnsupportedConstructs, c => c.Name == "SwitchExpression");
        // Should still be detected for pattern matching potential
        Assert.True(result.Dimensions[ScoreDimension.PatternMatchPotential].PatternCount > 0);
    }

    [Fact]
    public void AnalyzeSource_RelationalPattern_NoLongerUnsupported()
    {
        var source = """
            public class Service
            {
                public bool IsValid(int value)
                {
                    return value is > 0 and < 100;
                }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        // Relational and compound patterns are now supported - they should NOT appear in unsupported constructs
        Assert.DoesNotContain(result.UnsupportedConstructs, c => c.Name == "relational-pattern");
        Assert.DoesNotContain(result.UnsupportedConstructs, c => c.Name == "compound-pattern");
    }

    [Fact]
    public void AnalyzeSource_PrimaryConstructor_NowFullySupported()
    {
        var source = """
            public class Service(string name)
            {
                private readonly string _name = name;
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.False(result.WasSkipped);
        Assert.DoesNotContain(result.UnsupportedConstructs, c => c.Name == "primary-constructor");
    }

    [Fact]
    public void AnalyzeSource_LambdaExpression_NowSupported()
    {
        // Lambda expressions are now supported - they should not be flagged as unsupported
        var source = """
            using System;
            public class Service
            {
                public Func<int, int> GetDoubler() => x => x * 2;
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        // Lambda should not be in the unsupported constructs list
        Assert.DoesNotContain(result.UnsupportedConstructs, c => c.Name == "LambdaExpression");
    }

    [Fact]
    public void AnalyzeSource_ThrowExpressionInCoalesce_NotDetectedAsUnsupported()
    {
        var source = """
            public class Service
            {
                public string Name { get; }
                public Service(string name)
                {
                    Name = name ?? throw new ArgumentNullException(nameof(name));
                }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        // ?? throw is now fully supported — should NOT be in unsupported constructs
        Assert.DoesNotContain(result.UnsupportedConstructs, c => c.Name == "throw-expression");
    }

    [Fact]
    public void AnalyzeSource_ThrowExpressionInTernary_NowSupported()
    {
        var source = """
            public class Service
            {
                public int Check(bool flag)
                {
                    return flag ? 42 : throw new InvalidOperationException("nope");
                }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        // Ternary throws are now properly hoisted to guard statements
        Assert.DoesNotContain(result.UnsupportedConstructs, c => c.Name == "throw-expression");
    }

    [Fact]
    public void AnalyzeSource_GenericTypeConstraint_NowFullySupported()
    {
        var source = """
            public class Repository<T> where T : class, new()
            {
                public T Create() => new T();
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.False(result.WasSkipped);
        Assert.DoesNotContain(result.UnsupportedConstructs, c => c.Name == "generic-type-constraint");
    }

    [Fact]
    public void AnalyzeSource_DeclarationPattern_NowFullySupported()
    {
        var source = """
            public class Service
            {
                public void Process(object obj)
                {
                    if (obj is string text)
                    {
                        Console.WriteLine(text);
                    }
                }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.False(result.WasSkipped);
        Assert.DoesNotContain(result.UnsupportedConstructs, c => c.Name == "declaration-pattern");
    }

    [Fact]
    public void AnalyzeSource_OutParameter_DetectedAsUnsupported()
    {
        var source = """
            public class Parser
            {
                public bool TryParse(string input, out int result)
                {
                    result = 0;
                    return int.TryParse(input, out result);
                }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.True(result.HasUnsupportedConstructs);
        Assert.Contains(result.UnsupportedConstructs, c => c.Name == "ref-parameter");
    }

    [Fact]
    public void AnalyzeSource_ByReferenceParameters_DescribedAsNativeSinceF1()
    {
        // #943 (F1) converts ref/out/in natively and lowers simple out var; the analyzer must not
        // still say they are unsupported. They stay listed because some shapes are kept as C#
        // (FeatureSupport: ref-parameter/out-parameter/out-var Partial).
        var source = """
            public class Parser
            {
                public bool TryParse(string input, ref int count, out int result)
                {
                    count++;
                    return int.TryParse(input, out var parsed) && (result = parsed) >= 0;
                }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        var byRef = Assert.Single(result.UnsupportedConstructs, c => c.Name == "ref-parameter");
        Assert.Equal(2, byRef.Count);
        Assert.Contains("convert natively", byRef.Description);
        var outVar = Assert.Single(result.UnsupportedConstructs, c => c.Name == "out-var");
        Assert.Contains("lower to a mutable binding", outVar.Description);
        Assert.Contains("collides with nothing", outVar.Description); // RO-DECL-1 bounds, not "always"
        Assert.All(result.UnsupportedConstructs.Where(c => c.Name is "ref-parameter" or "out-var"),
            c => Assert.DoesNotContain("not yet supported", c.Description));
    }

    [Fact]
    public void AnalyzeSource_NestedGenericType_NowFullySupported()
    {
        var source = """
            using System;
            using System.Linq.Expressions;
            public class Service
            {
                public void Process(Expression<Func<string, bool>> predicate) { }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.False(result.WasSkipped);
        Assert.DoesNotContain(result.UnsupportedConstructs, c => c.Name == "nested-generic-type");
    }

    [Fact]
    public void AnalyzeSource_RangeExpression_NowFullySupported()
    {
        var source = """
            public class Service
            {
                public int[] GetSlice(int[] array)
                {
                    return array[1..5];
                }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.False(result.WasSkipped);
        Assert.DoesNotContain(result.UnsupportedConstructs, c => c.Name == "range-expression");
    }

    [Fact]
    public void AnalyzeSource_SimpleCode_NoUnsupportedConstructs()
    {
        var source = """
            public class Calculator
            {
                public int Add(int a, int b)
                {
                    return a + b;
                }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.False(result.HasUnsupportedConstructs);
        Assert.Empty(result.UnsupportedConstructs);
    }

    #endregion

    #region Unsupported Constructs Penalty

    [Fact]
    public void AnalyzeSource_UnsupportedConstructs_ReduceScore()
    {
        // Code with unsupported construct (await-foreach, still NotSupported)
        var sourceWithUnsupported = """
            using System.Collections.Generic;
            public class Service
            {
                public string? Name { get; set; }

                public async void Process(IAsyncEnumerable<string> items)
                {
                    await foreach (var item in items)
                    {
                        Name = item;
                    }
                }
            }
            """;

        // Similar code without unsupported constructs
        var sourceWithoutUnsupported = """
            public class Service
            {
                public string? Name { get; set; }

                public void Process(string input)
                {
                    if (input == null)
                        throw new ArgumentNullException(nameof(input));

                    // Supported: simple assignment
                    Name = input;
                }
            }
            """;

        var resultWithUnsupported = _analyzer.AnalyzeSource(sourceWithUnsupported, "test.cs", "test.cs");
        var resultWithoutUnsupported = _analyzer.AnalyzeSource(sourceWithoutUnsupported, "test.cs", "test.cs");

        // Score should be lower when unsupported constructs are present
        Assert.True(resultWithUnsupported.TotalScore < resultWithoutUnsupported.TotalScore,
            $"Expected unsupported score ({resultWithUnsupported.TotalScore}) < supported score ({resultWithoutUnsupported.TotalScore})");
    }

    [Fact]
    public void AnalyzeSource_MultipleUnsupportedConstructs_CompoundPenalty()
    {
        // Uses await-foreach and await-using (both still NotSupported)
        var source = """
            using System;
            using System.Collections.Generic;
            public class Service
            {
                public async void Process(IAsyncEnumerable<IAsyncDisposable> items)
                {
                    await foreach (var item in items)
                    {
                        await using (item)
                        {
                        }
                    }
                }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.False(result.WasSkipped, "Analysis should not skip this source");
        Assert.True(result.HasUnsupportedConstructs);
        Assert.True(result.UnsupportedConstructs.Count >= 2,
            $"Expected at least 2 unsupported constructs (await-foreach + await-using), got {result.UnsupportedConstructs.Count}");
        Assert.Contains(result.UnsupportedConstructs, c => c.Name == "await-foreach");
        Assert.Contains(result.UnsupportedConstructs, c => c.Name == "await-using");
    }

    #endregion

    #region Phase 2 Unsupported Constructs Detection

    [Fact]
    public void AnalyzeSource_YieldReturn_DetectedAsUnsupported()
    {
        var source = """
            using System.Collections.Generic;
            public class Generator
            {
                public IEnumerable<int> GetNumbers()
                {
                    yield return 1;
                    yield return 2;
                }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        // yield-return is now fully supported
        Assert.DoesNotContain(result.UnsupportedConstructs, c => c.Name == "yield-return");
    }

    [Fact]
    public void AnalyzeSource_GotoStatement_NotDetectedAsUnsupported()
    {
        var source = """
            public class Service
            {
                public void Process()
                {
                    int i = 0;
                start:
                    i++;
                    if (i < 10) goto start;
                }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.False(result.WasSkipped);
        // goto and labeled-statement are now fully supported
        Assert.DoesNotContain(result.UnsupportedConstructs, c => c.Name == "goto");
        Assert.DoesNotContain(result.UnsupportedConstructs, c => c.Name == "labeled-statement");
    }

    [Fact]
    public void AnalyzeSource_UnsafeCode_PointersKeptAsCSharp()
    {
        var source = """
            public class UnsafeService
            {
                public unsafe void Process()
                {
                    int x = 10;
                    int* p = &x;
                }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.False(result.WasSkipped);
        // unsafe is supported; 0.30 has no native pointer syntax, so pointers stay C#.
        Assert.DoesNotContain(result.UnsupportedConstructs, c => c.Name == "unsafe");
        Assert.Contains(result.UnsupportedConstructs, c => c.Name == "pointer");
    }

    [Fact]
    public void AnalyzeSource_VolatileField_NotDetectedAsUnsupported()
    {
        var source = """
            public class ThreadSafe
            {
                private volatile int _counter;
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.False(result.WasSkipped);
        // Volatile fields are now fully supported
        Assert.DoesNotContain(result.UnsupportedConstructs, c => c.Name == "volatile");
    }

    [Fact]
    public void AnalyzeSource_OperatorOverload_NotDetectedAsUnsupported()
    {
        var source = """
            public class Vector
            {
                public int X { get; set; }
                public static Vector operator +(Vector a, Vector b)
                {
                    return new Vector { X = a.X + b.X };
                }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.False(result.WasSkipped);
        // Operator overloads are now fully supported via §OP tags
        Assert.DoesNotContain(result.UnsupportedConstructs, c => c.Name == "operator-overload");
    }

    [Fact]
    public void AnalyzeSource_ImplicitConversion_NotDetectedAsUnsupported()
    {
        var source = """
            public class Wrapper
            {
                public int Value { get; set; }
                public static implicit operator int(Wrapper w) => w.Value;
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.False(result.WasSkipped);
        // Implicit conversions are now fully supported via §OP tags
        Assert.DoesNotContain(result.UnsupportedConstructs, c => c.Name == "implicit-conversion");
    }

    [Fact]
    public void AnalyzeSource_ExtensionMethod_NotDetectedAsUnsupported()
    {
        var source = """
            public static class StringExtensions
            {
                public static int WordCount(this string str)
                {
                    return str.Split(' ').Length;
                }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.False(result.WasSkipped);
        // Extension methods are now fully supported via :this modifier
        Assert.DoesNotContain(result.UnsupportedConstructs, c => c.Name == "extension-method");
    }

    [Fact]
    public void AnalyzeSource_InParameter_NowFullySupported()
    {
        var source = """
            public class Service
            {
                public void Process(in int value)
                {
                    var x = value * 2;
                }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.False(result.WasSkipped);
        Assert.DoesNotContain(result.UnsupportedConstructs, c => c.Name == "in-parameter");
    }

    [Fact]
    public void AnalyzeSource_OverflowBlocksWithAssignmentsButNotValueReturnsAreBlockers()
    {
        var source = """
            public class Calculator
            {
                public int Wrap(int x) { unchecked { return x + 1; } }
                public int Add(int a, int b)
                {
                    checked { a += b; }
                    unchecked { b += a; }
                    return checked(a + unchecked(b + 1));
                }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.False(result.WasSkipped);
        var blocker = Assert.Single(result.UnsupportedConstructs);
        Assert.Equal("checked-block", blocker.Name);
        Assert.Equal(2, blocker.Count);
        Assert.Contains("checked { ... }", blocker.Examples);
        Assert.Contains("unchecked { ... }", blocker.Examples);
    }

    [Fact]
    public void AnalyzeSource_WithExpression_NowFullySupported()
    {
        var source = """
            public record Person(string Name, int Age);
            public class Service
            {
                public Person Clone(Person p)
                {
                    return p with { Name = "Clone" };
                }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.False(result.WasSkipped);
        Assert.DoesNotContain(result.UnsupportedConstructs, c => c.Name == "with-expression");
    }

    [Fact]
    public void AnalyzeSource_InitAccessor_NowFullySupported()
    {
        var source = """
            public class Config
            {
                public string Name { get; init; }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.False(result.WasSkipped);
        Assert.DoesNotContain(result.UnsupportedConstructs, c => c.Name == "init-accessor");
    }

    [Fact]
    public void AnalyzeSource_RequiredMember_NowFullySupported()
    {
        var source = """
            public class Person
            {
                public required string Name { get; set; }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.False(result.WasSkipped);
        Assert.DoesNotContain(result.UnsupportedConstructs, c => c.Name == "required-member");
    }

    [Fact]
    public void AnalyzeSource_ListPattern_NowFullySupported()
    {
        var source = """
            public class Matcher
            {
                public bool IsFirstTwo(int[] arr)
                {
                    return arr is [1, 2, ..];
                }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.False(result.WasSkipped);
        Assert.DoesNotContain(result.UnsupportedConstructs, c => c.Name == "list-pattern");
    }

    [Fact]
    public void AnalyzeSource_RefStruct_DetectedAsUnsupported()
    {
        var source = """
            public ref struct RefSpan
            {
                public int Length;
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.True(result.HasUnsupportedConstructs);
        Assert.Contains(result.UnsupportedConstructs, c => c.Name == "ref-struct");
    }

    [Fact]
    public void AnalyzeSource_StaticAbstractMember_DetectedAsUnsupported()
    {
        var source = """
            public interface IAddable<T>
            {
                static abstract T Add(T a, T b);
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.True(result.HasUnsupportedConstructs);
        Assert.Contains(result.UnsupportedConstructs, c => c.Name == "static-abstract-member");
    }

    #endregion

    #region Phase 3 Unsupported Constructs Detection

    [Fact]
    public void AnalyzeSource_LockStatement_NotDetectedAsUnsupported()
    {
        var source = """
            public class ThreadSafe
            {
                private readonly object _lock = new object();
                private int _counter;

                public void Increment()
                {
                    lock (_lock)
                    {
                        _counter++;
                    }
                }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        // Lock statements are now fully supported
        Assert.DoesNotContain(result.UnsupportedConstructs, c => c.Name == "lock-statement");
    }

    [Fact]
    public void AnalyzeSource_AwaitForeach_DetectedAsUnsupported()
    {
        var source = """
            using System.Collections.Generic;
            using System.Threading.Tasks;
            public class AsyncProcessor
            {
                public async Task ProcessAsync(IAsyncEnumerable<int> items)
                {
                    await foreach (var item in items)
                    {
                        await Task.Delay(1);
                    }
                }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.True(result.HasUnsupportedConstructs);
        Assert.Contains(result.UnsupportedConstructs, c => c.Name == "await-foreach");
    }

    [Fact]
    public void AnalyzeSource_AwaitUsing_DetectedAsUnsupported()
    {
        var source = """
            using System;
            using System.Threading.Tasks;
            public class AsyncService
            {
                public async Task ProcessAsync()
                {
                    await using var resource = new AsyncDisposable();
                }
            }
            public class AsyncDisposable : IAsyncDisposable
            {
                public ValueTask DisposeAsync() => ValueTask.CompletedTask;
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.True(result.HasUnsupportedConstructs);
        Assert.Contains(result.UnsupportedConstructs, c => c.Name == "await-using");
    }

    [Fact]
    public void AnalyzeSource_ScopedParameter_DetectedAsUnsupported()
    {
        var source = """
            using System;
            public class Service
            {
                public void Process(scoped ReadOnlySpan<int> span)
                {
                    var len = span.Length;
                }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.Contains(result.UnsupportedConstructs, c =>
            c.Name == "scoped-parameter");
    }

    [Fact]
    public void AnalyzeSource_CollectionExpression_NotDetectedAsUnsupported()
    {
        var source = """
            using System.Collections.Generic;
            public class Service
            {
                public List<int> GetNumbers()
                {
                    return [1, 2, 3, 4, 5];
                }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.False(result.WasSkipped);
        // Collection expressions are now fully supported
        Assert.DoesNotContain(result.UnsupportedConstructs, c => c.Name == "collection-expression");
    }

    [Fact]
    public void AnalyzeSource_ReadonlyStruct_NowFullySupported()
    {
        var source = """
            public readonly struct Point
            {
                public int X { get; }
                public int Y { get; }

                public Point(int x, int y)
                {
                    X = x;
                    Y = y;
                }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.False(result.WasSkipped);
        Assert.DoesNotContain(result.UnsupportedConstructs, c => c.Name == "readonly-struct");
    }

    #endregion

    #region Phase 4 Unsupported Constructs Detection (C# 11-13)

    [Fact]
    public void AnalyzeSource_DefaultLambdaParameter_DetectedAsUnsupported()
    {
        var source = """
            using System;
            public class Service
            {
                public Func<int, int> GetAdder()
                {
                    return (int x = 5) => x + 1;
                }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.True(result.HasUnsupportedConstructs);
        Assert.Contains(result.UnsupportedConstructs, c => c.Name == "default-lambda-parameter");
    }

    [Fact]
    public void AnalyzeSource_FileScopedType_DetectedAsUnsupported()
    {
        var source = """
            file class InternalHelper
            {
                public void DoWork() { }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.True(result.HasUnsupportedConstructs);
        Assert.Contains(result.UnsupportedConstructs, c => c.Name == "file-scoped-type");
    }

    [Fact]
    public void AnalyzeSource_Utf8StringLiteral_NotDetectedAsUnsupported_WhenFullySupported()
    {
        var source = """
            public class Service
            {
                public ReadOnlySpan<byte> GetBytes()
                {
                    return "Hello"u8;
                }
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        // UTF-8 string literals are now fully supported, so they should not appear as unsupported
        Assert.DoesNotContain(result.UnsupportedConstructs, c => c.Name == "utf8-string-literal");
    }

    [Fact]
    public void AnalyzeSource_GenericAttribute_DetectedAsUnsupported()
    {
        var source = """
            using System;

            public class TypedAttribute<T> : Attribute { }

            [TypedAttribute<string>]
            public class Service
            {
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.True(result.HasUnsupportedConstructs);
        Assert.Contains(result.UnsupportedConstructs, c => c.Name == "generic-attribute");
    }

    [Fact]
    public void AnalyzeSource_UsingTypeAlias_DetectedAsUnsupported()
    {
        var source = """
            using Point = (int X, int Y);

            public class Service
            {
                public Point GetOrigin() => (0, 0);
            }
            """;

        var result = _analyzer.AnalyzeSource(source, "test.cs", "test.cs");

        Assert.True(result.HasUnsupportedConstructs);
        Assert.Contains(result.UnsupportedConstructs, c => c.Name == "using-type-alias");
    }

    #endregion
}
