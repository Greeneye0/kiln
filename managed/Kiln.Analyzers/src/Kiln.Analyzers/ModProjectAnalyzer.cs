// SPDX-License-Identifier: MIT
using System;
using System.Collections.Generic;
using System.Collections.Immutable;
using System.Linq;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Diagnostics;

namespace Kiln.Analyzers;

/// <summary>KILN108 checks service references against the services declared by the project.</summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class ModProjectAnalyzer : DiagnosticAnalyzer
{
    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics =>
        ImmutableArray.Create(Descriptors.MissingService);

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var global = start.Options.AnalyzerConfigOptionsProvider.GlobalOptions;
            // Kiln.Sdk passes KilnServicesList (comma-separated: .editorconfig cuts values at ';').
            if (global.TryGetValue("build_property.KilnServicesList", out var list) || global.TryGetValue("build_property.KilnServices", out list))
            {
                var declared = new HashSet<string>(
                    list.Split(new[] { ';', ',' }, StringSplitOptions.RemoveEmptyEntries).Select(s => s.Trim()).Where(s => s.Length > 0),
                    StringComparer.OrdinalIgnoreCase);
                start.RegisterSemanticModelAction(ctx => AnalyzeServices(ctx, declared));
            }
        });
    }

    // KilnServices "Stations" (0.2.0-dev.29.15): the production stations and bases, which live in Kiln.Blocks' assembly. Its
    // types and members are these (World/Stations/*.cs, World/StationRuntime.cs), plus Kiln.ServerUi's (ServerUi/*.cs: the
    // server windows, which the SDK also resolves to Kiln.Blocks under Stations; 0.2.0-dev.31.34); the rest of Kiln.Blocks
    // still asks for Blocks.
    private static readonly System.Text.RegularExpressions.Regex StationsTypes = new(
        "^(Stations|Bases|BaseId|BaseIdChange|BaseInfo|BaseAltar|Station[A-Za-z]*|Ingredient(Category|Option)|CategoryChoice|Fill(Options|Mode|Plan|Input|Limit)|StopWhen|CollectWhat|BasesChangedEvent"
        + "|ServerUi[A-Za-z]*|Server(Window|Page|Row|TextStyle|CheckState|Check|FieldKind|Choice)|Server[A-Za-z]+Row)$",
        System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    internal static bool IsStationsApi(ISymbol sym)
    {
        for (var t = sym as INamedTypeSymbol ?? sym.ContainingType; t is not null; t = t.ContainingType)
            if (StationsTypes.IsMatch(t.Name)) return true;
        return false;
    }

    private static void AnalyzeServices(SemanticModelAnalysisContext ctx, HashSet<string> declared)
    {
        var reported = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var root = ctx.SemanticModel.SyntaxTree.GetRoot(ctx.CancellationToken);
        foreach (var name in root.DescendantNodes().OfType<SimpleNameSyntax>())
        {
            if (name.Parent is QualifiedNameSyntax q && q.Left == name) continue;  // the namespace part of Kiln.X.Y
            if (name.Ancestors().Any(a => a is UsingDirectiveSyntax)) continue;
            var sym = ctx.SemanticModel.GetSymbolInfo(name, ctx.CancellationToken).Symbol;
            if (sym is null || sym is INamespaceSymbol) continue;
            var service = KilnApis.ServiceOf(sym.ContainingAssembly);
            if (service == "Blocks" && IsStationsApi(sym)) service = declared.Contains("Blocks") ? "Blocks" : "Stations";
            if (service is null || declared.Contains(service) || !reported.Add(service)) continue;
            var display = sym is IMethodSymbol { MethodKind: MethodKind.Constructor } ctor ? ctor.ContainingType.Name : Syntax.Display(sym);
            ctx.ReportDiagnostic(Diagnostic.Create(Descriptors.MissingService, name.GetLocation(), display, service));
        }
    }
}
