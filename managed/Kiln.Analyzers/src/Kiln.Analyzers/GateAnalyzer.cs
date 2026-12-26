// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.IO;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;
using Microsoft.CodeAnalysis.Text;

namespace Kiln.Analyzers;

/// <summary>
/// The Gate's hints (0.2.0-dev.32 round 3, docs/kiln/services/gate.md), info level, never errors and never a refusal (D6):
/// KILN140 names code that reaches game memory outside the Gate's fields (Kiln.Memory's reads, writes and patches; a write into
/// a game component through a pointer outside a declared ECS program) and the Gate form that owns it; KILN141, in a mod built for
/// the Gate (generation 1), names each relative op of a Content.* call or a data pack section, whose base moves from the game's
/// value to the value beneath it.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class GateAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(Descriptors.GameDataOutsideTheGate, Descriptors.RelativeOpNowStacks);

    private static readonly string[] RelativeKeys = { "mul", "add", "raiseOnly", "lowerOnly" };
    // data pack sections whose ops are Content's (the registry section's are registry edits, composed by the registry's rules)
    private static readonly HashSet<string> NotContent = new(StringComparer.Ordinal) { "registry", "$schema", "resourcePatches", "resourceCopies" };

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var c = start.Compilation;
            var memory = c.GetTypeByMetadataName("Kiln.Memory");
            var content = c.GetTypeByMetadataName("Kiln.Content");
            var programContext = c.GetTypeByMetadataName("Kiln.EcsProgramContext");
            var generation = Generation(start.Options);
            if (memory is not null || (generation == 1 && content is not null))
                start.RegisterOperationAction(ctx => Invocation(ctx, memory, generation == 1 ? content : null), OperationKind.Invocation);
            start.RegisterSyntaxNodeAction(ctx => PointerWrite(ctx, programContext),
                SyntaxKind.SimpleAssignmentExpression, SyntaxKind.AddAssignmentExpression, SyntaxKind.SubtractAssignmentExpression,
                SyntaxKind.MultiplyAssignmentExpression, SyntaxKind.DivideAssignmentExpression, SyntaxKind.OrAssignmentExpression,
                SyntaxKind.AndAssignmentExpression);
            if (generation == 1) start.RegisterAdditionalFileAction(DataPack);
        });
    }

    /// <summary>The build's generation: 1 when the SDK stamps <c>"gate": 1</c> (its default, <c>$(KilnGate)</c> empty, 1 or true) and
    /// the project's own kiln.mod.json does not say <c>"gate": 0</c>; 0 for KilnGate=0 or a manifest that says 0; -1 outside the
    /// SDK's build (no KilnGate property at all: nothing is said).</summary>
    internal static int Generation(AnalyzerOptions options)
    {
        foreach (var file in options.AdditionalFiles)
        {
            if (!string.Equals(Path.GetFileName(file.Path), "kiln.mod.json", StringComparison.OrdinalIgnoreCase)) continue;
            var doc = file.GetText() is { } t ? JsonSpans.Parse(t.ToString()) : null;
            if (doc?.Find("gate")?.Value is { Type: JsonSpans.Kind.Number } g) return g.Text == "0" ? 0 : g.Text == "1" ? 1 : -1;
        }
        if (!options.AnalyzerConfigOptionsProvider.GlobalOptions.TryGetValue("build_property.KilnGate", out var gate)) return -1;
        return gate.Trim() switch
        {
            "" or "1" or "true" => 1,
            "0" or "false" => 0,
            _ => -1,
        };
    }

    private static void Invocation(OperationAnalysisContext ctx, INamedTypeSymbol? memory, INamedTypeSymbol? content)
    {
        var call = (IInvocationOperation)ctx.Operation;
        var m = call.TargetMethod;
        if (memory is not null && SymbolEqualityComparer.Default.Equals(m.ContainingType, memory))
        {
            var (verb, instead) = m.Name switch
            {
                "Read" or "TryRead" or "ReadBytes" => ("reads", "GateRaw.Read names the place, and a registry view or a Gate field reads a Kiln value"),
                "Write" => ("writes", "GateRaw.Write owns the write (journaled, reverted when the mod goes), and a registry or Gate field outlives game updates"),
                "Patch" => ("patches", "GateRaw.Patch owns the patch (restored when the mod goes); a hook is for behaviour, a registry field for data"),
                _ => (null, null),
            };
            if (verb is not null)
                ctx.ReportDiagnostic(Diagnostic.Create(Descriptors.GameDataOutsideTheGate, call.Syntax.GetLocation(), "Memory." + m.Name, verb, instead));
            return;
        }
        if (content is null || !SymbolEqualityComparer.Default.Equals(m.ContainingType, content) || m.Name != "Apply") return;
        var json = call.Arguments.FirstOrDefault(a => a.Parameter?.Name == "json")?.Value.ConstantValue;
        if (json is not { HasValue: true, Value: string text }) return;
        var doc = JsonSpans.Parse(text);
        if (doc is not { Type: JsonSpans.Kind.Object }) return;
        var ops = new SortedSet<string>(StringComparer.Ordinal);
        foreach (var top in doc.Members)
            if (!NotContent.Contains(top.Key)) Relative(top.Value, ops, null);
        if (ops.Count > 0)
            ctx.ReportDiagnostic(Diagnostic.Create(Descriptors.RelativeOpNowStacks, call.Syntax.GetLocation(), "Content.Apply", string.Join(", ", ops)));
    }

    // the relative op keys anywhere under v; first: the first such member (for a location)
    private static void Relative(JsonSpans v, SortedSet<string> ops, List<JsonSpans.Member>? first)
    {
        if (v.Type == JsonSpans.Kind.Array)
        {
            foreach (var i in v.Items) Relative(i, ops, first);
            return;
        }
        if (v.Type != JsonSpans.Kind.Object) return;
        foreach (var m in v.Members)
        {
            if (Array.IndexOf(RelativeKeys, m.Key) >= 0 && (m.Value.Type == JsonSpans.Kind.Number || (m.Value.Type == JsonSpans.Kind.Literal && m.Value.Text == "true")))
            {
                ops.Add(m.Key);
                if (first is { Count: 0 }) first.Add(m);
                continue;
            }
            Relative(m.Value, ops, first);
        }
    }

    // a mod's data pack (content/*.json): one hint per section that holds relative ops, at the first of them
    private static void DataPack(AdditionalFileAnalysisContext ctx)
    {
        var path = ctx.AdditionalFile.Path;
        if (!path.EndsWith(".json", StringComparison.OrdinalIgnoreCase)) return;
        if (!string.Equals(Path.GetFileName(Path.GetDirectoryName(path)), "content", StringComparison.OrdinalIgnoreCase)) return;
        var text = ctx.AdditionalFile.GetText(ctx.CancellationToken);
        if (text is null) return;
        var doc = JsonSpans.Parse(text.ToString());
        if (doc is not { Type: JsonSpans.Kind.Object }) return;
        foreach (var top in doc.Members)
        {
            if (NotContent.Contains(top.Key)) continue;
            var ops = new SortedSet<string>(StringComparer.Ordinal);
            var first = new List<JsonSpans.Member>();
            Relative(top.Value, ops, first);
            if (ops.Count == 0) continue;
            var span = TextSpan.FromBounds(first[0].KeyStart, first[0].KeyEnd);
            ctx.ReportDiagnostic(Diagnostic.Create(Descriptors.RelativeOpNowStacks, Location.Create(path, span, text.Lines.GetLinePositionSpan(span)),
                $"the \"{top.Key}\" section of {Path.GetFileName(path)}", string.Join(", ", ops)));
        }
    }

    // p->field = x (or x += ...) where p points at a game component struct (Kiln.Game's Kiln.GameTypes), outside a declared ECS
    // program (a method or lambda with an EcsProgramContext parameter: the program's own write slot)
    private static void PointerWrite(SyntaxNodeAnalysisContext ctx, INamedTypeSymbol? programContext)
    {
        var assign = (AssignmentExpressionSyntax)ctx.Node;
        ExpressionSyntax? pointer = assign.Left switch
        {
            MemberAccessExpressionSyntax { RawKind: (int)SyntaxKind.PointerMemberAccessExpression } p => p.Expression,
            MemberAccessExpressionSyntax { Expression: ParenthesizedExpressionSyntax { Expression: PrefixUnaryExpressionSyntax { RawKind: (int)SyntaxKind.PointerIndirectionExpression } d } } => d.Operand,
            _ => null,
        };
        if (pointer is null) return;
        if (ctx.SemanticModel.GetTypeInfo(pointer, ctx.CancellationToken).Type is not IPointerTypeSymbol { PointedAtType: { } pointed }) return;
        if (pointed.ContainingNamespace?.ToDisplayString() != "Kiln.GameTypes") return;
        if (programContext is not null && InProgram(assign, ctx.SemanticModel, programContext, ctx.CancellationToken)) return;
        ctx.ReportDiagnostic(Diagnostic.Create(Descriptors.GameDataOutsideTheGate, assign.GetLocation(), "this assignment", "writes",
            $"{pointed.Name} is a live game component: write it in a declared ECS program (its write slot) or through the Gate's frame writes, which own it"));
    }

    private static bool InProgram(SyntaxNode node, SemanticModel model, INamedTypeSymbol programContext, System.Threading.CancellationToken ct)
    {
        for (var n = node.Parent; n is not null; n = n.Parent)
        {
            var parameters = n switch
            {
                BaseMethodDeclarationSyntax m => m.ParameterList.Parameters.ToList(),
                LocalFunctionStatementSyntax f => f.ParameterList.Parameters.ToList(),
                ParenthesizedLambdaExpressionSyntax l => l.ParameterList.Parameters.ToList(),
                SimpleLambdaExpressionSyntax s => new List<ParameterSyntax> { s.Parameter },
                AnonymousMethodExpressionSyntax a when a.ParameterList is not null => a.ParameterList.Parameters.ToList(),
                _ => null,
            };
            if (parameters is null) continue;
            foreach (var p in parameters)
                if (model.GetDeclaredSymbol(p, ct) is IParameterSymbol { Type: { } t } && SymbolEqualityComparer.Default.Equals(t, programContext)) return true;
        }
        return false;
    }
}
