// SPDX-License-Identifier: MIT
using System.Collections.Immutable;
using System.Composition;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.CodeActions;
using Microsoft.CodeAnalysis.CodeFixes;
using Microsoft.CodeAnalysis.CSharp;
using Microsoft.CodeAnalysis.CSharp.Syntax;
using Microsoft.CodeAnalysis.Formatting;
using Microsoft.CodeAnalysis.Simplification;
using static Microsoft.CodeAnalysis.CSharp.SyntaxFactory;

namespace Kiln.Analyzers;

/// <summary>KILN101: wrap the statement (or expression body) in Scheduler.Post(() => ...).</summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(TickThreadCodeFix)), Shared]
public sealed class TickThreadCodeFix : CodeFixProvider
{
    public override ImmutableArray<string> FixableDiagnosticIds => ImmutableArray.Create(Descriptors.TickThreadOffThread.Id);
    public override FixAllProvider? GetFixAllProvider() => null;

    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var d = context.Diagnostics[0];
        if (!d.Properties.TryGetValue(TickThreadAnalyzer.SchedulerKey, out var scheduler) || scheduler is null) return;
        var root = await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
        var node = root?.FindNode(d.Location.SourceSpan, getInnermostNodeForTie: true);
        if (root is null || node is null) return;
        var fn = Syntax.EnclosingFunction(node);
        var stmt = node.AncestorsAndSelf().OfType<StatementSyntax>().FirstOrDefault();
        SyntaxNode? target = null;
        if (stmt is ExpressionStatementSyntax && Syntax.EnclosingFunction(stmt) == fn) target = stmt;
        else if (fn is AnonymousFunctionExpressionSyntax { ExpressionBody: { } body } && body.Span.Contains(node.Span)) target = body;
        if (target is null) return;
        var model = await context.Document.GetSemanticModelAsync(context.CancellationToken).ConfigureAwait(false);
        if (model is null) return;
        // an assignment to a local or a parameter would happen later, after the code that reads it: no fix
        if (target is ExpressionStatementSyntax { Expression: AssignmentExpressionSyntax assign }
            && model.GetSymbolInfo(assign.Left, context.CancellationToken).Symbol is ILocalSymbol or IParameterSymbol) return;
        SyntaxNode replacement = (target is ExpressionStatementSyntax es
            ? (SyntaxNode)ExpressionStatement(Post(scheduler, es.Expression.WithoutTrivia())).WithTriviaFrom(es)
            : Post(scheduler, ((ExpressionSyntax)target).WithoutTrivia()).WithTriviaFrom(target)).WithAdditionalAnnotations(Formatter.Annotation);
        var changed = context.Document.WithSyntaxRoot(root.ReplaceNode(target, replacement));
        // an await in a lambda that is not async, a lambda's value lost: the wrapped code must not add a compile error
        if (!await NoNewErrors(context.Document, changed, fn ?? target, context.CancellationToken).ConfigureAwait(false)) return;
        context.RegisterCodeFix(CodeAction.Create($"Run it on the tick thread ({scheduler}.Post)", _ => Task.FromResult(changed),
            nameof(TickThreadCodeFix)), d);
    }

    // The errors in the member around the change, before and after it (a member's errors only: the rest of the file does
    // not change).
    private static async Task<bool> NoNewErrors(Document before, Document after, SyntaxNode near, CancellationToken ct)
    {
        var member = near.AncestorsAndSelf().OfType<MemberDeclarationSyntax>().FirstOrDefault();
        if (member is null) return true;
        var oldModel = await before.GetSemanticModelAsync(ct).ConfigureAwait(false);
        var newRoot = await after.GetSyntaxRootAsync(ct).ConfigureAwait(false);
        var newModel = await after.GetSemanticModelAsync(ct).ConfigureAwait(false);
        if (oldModel is null || newRoot is null || newModel is null) return false;
        // the member in the new tree: the one at the same start (the change is inside it, so its start stays)
        var newMember = newRoot.FindToken(member.SpanStart).Parent?.AncestorsAndSelf().OfType<MemberDeclarationSyntax>()
            .FirstOrDefault(m => m.SpanStart == member.SpanStart);
        if (newMember is null) return false;
        int Errors(SemanticModel m, SyntaxNode n) => m.GetDiagnostics(n.Span, ct).Count(x => x.Severity == DiagnosticSeverity.Error);
        return Errors(newModel, newMember) <= Errors(oldModel, member);
    }

    private static InvocationExpressionSyntax Post(string scheduler, ExpressionSyntax body) =>
        InvocationExpression(ParseExpression($"{scheduler}.Post"),
            ArgumentList(SingletonSeparatedList(Argument(ParenthesizedLambdaExpression(body)))));
}

/// <summary>KILN102: async void → async Task.</summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(AsyncVoidCodeFix)), Shared]
public sealed class AsyncVoidCodeFix : CodeFixProvider
{
    public override ImmutableArray<string> FixableDiagnosticIds => ImmutableArray.Create(Descriptors.AsyncVoid.Id);
    public override FixAllProvider? GetFixAllProvider() => WellKnownFixAllProviders.BatchFixer;

    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var d = context.Diagnostics[0];
        if (!d.Properties.TryGetValue(AsyncVoidAnalyzer.FixKey, out var fix) || fix != "task") return;
        var root = await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
        var method = root?.FindToken(d.Location.SourceSpan.Start).Parent?.AncestorsAndSelf().OfType<MethodDeclarationSyntax>().FirstOrDefault();
        if (root is null || method is null) return;
        context.RegisterCodeFix(CodeAction.Create("Return Task", ct =>
        {
            var task = ParseTypeName("System.Threading.Tasks.Task").WithTriviaFrom(method.ReturnType).WithAdditionalAnnotations(Simplifier.Annotation);
            return Task.FromResult(context.Document.WithSyntaxRoot(root.ReplaceNode(method, method.WithReturnType(task))));
        }, nameof(AsyncVoidCodeFix)), d);
    }
}

/// <summary>KILN103: add `Event -= Handler;` to OnUnload.</summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(ProcessWideEventCodeFix)), Shared]
public sealed class ProcessWideEventCodeFix : CodeFixProvider
{
    public override ImmutableArray<string> FixableDiagnosticIds => ImmutableArray.Create(Descriptors.ProcessWideEvent.Id);
    public override FixAllProvider? GetFixAllProvider() => null;

    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var d = context.Diagnostics[0];
        if (!d.Properties.TryGetValue(ProcessWideAnalyzer.FixKey, out var fix) || fix != "unsubscribe") return;
        var root = await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
        var add = root?.FindNode(d.Location.SourceSpan).AncestorsAndSelf().OfType<AssignmentExpressionSyntax>().FirstOrDefault();
        var type = add?.Ancestors().OfType<ClassDeclarationSyntax>().FirstOrDefault();
        if (root is null || add is null || type is null) return;
        var remove = ExpressionStatement(AssignmentExpression(SyntaxKind.SubtractAssignmentExpression,
            add.Left.WithoutTrivia(), add.Right.WithoutTrivia()));
        if (await OnUnload.AppendAsync(context.Document, type, remove, context.CancellationToken).ConfigureAwait(false) is not { } changed) return;
        context.RegisterCodeFix(CodeAction.Create("Remove the handler in OnUnload", _ => Task.FromResult(changed), nameof(ProcessWideEventCodeFix)), d);
    }
}

/// <summary>KILN105: .Result / .Wait() / .GetAwaiter().GetResult() → await; Thread.Sleep(n) → await Task.Delay(n).</summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(BlockingCodeFix)), Shared]
public sealed class BlockingCodeFix : CodeFixProvider
{
    public override ImmutableArray<string> FixableDiagnosticIds => ImmutableArray.Create(Descriptors.BlockingCall.Id);
    public override FixAllProvider? GetFixAllProvider() => WellKnownFixAllProviders.BatchFixer;

    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var d = context.Diagnostics[0];
        if (!d.Properties.TryGetValue(BlockingAnalyzer.FixKey, out var fix) || fix is null) return;
        var root = await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
        var node = root?.FindNode(d.Location.SourceSpan, getInnermostNodeForTie: true) as ExpressionSyntax;
        if (root is null || node is null) return;
        ExpressionSyntax? replacement = (fix, node) switch
        {
            ("awaitResult", MemberAccessExpressionSyntax ma) => Await(ma.Expression),
            ("awaitWait", InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax ma }) => Await(ma.Expression),
            ("awaitGetResult", InvocationExpressionSyntax
            {
                Expression: MemberAccessExpressionSyntax { Expression: InvocationExpressionSyntax { Expression: MemberAccessExpressionSyntax ga } }
            }) => Await(ga.Expression),
            ("delay", InvocationExpressionSyntax sleep) => Await(InvocationExpression(
                ParseExpression("System.Threading.Tasks.Task.Delay").WithAdditionalAnnotations(Simplifier.Annotation), sleep.ArgumentList)),
            _ => null,
        };
        if (replacement is null) return;
        var title = fix == "delay" ? "Use await Task.Delay" : "Use await";
        context.RegisterCodeFix(CodeAction.Create(title, ct =>
        {
            var r = (node.Parent is MemberAccessExpressionSyntax or ElementAccessExpressionSyntax ? ParenthesizedExpression(replacement) : replacement)
                .WithTriviaFrom(node);
            return Task.FromResult(context.Document.WithSyntaxRoot(root.ReplaceNode(node, r)));
        }, nameof(BlockingCodeFix) + fix), d);
    }

    private static ExpressionSyntax Await(ExpressionSyntax e) => AwaitExpression(e.WithoutTrivia());
}

/// <summary>KILN106: add `member?.Dispose();` to OnUnload (`member?.Unregister(null);` for a RegisteredWaitHandle).</summary>
[ExportCodeFixProvider(LanguageNames.CSharp, Name = nameof(UnreleasedCodeFix)), Shared]
public sealed class UnreleasedCodeFix : CodeFixProvider
{
    public override ImmutableArray<string> FixableDiagnosticIds => ImmutableArray.Create(Descriptors.Unreleased.Id);
    public override FixAllProvider? GetFixAllProvider() => null;

    public override async Task RegisterCodeFixesAsync(CodeFixContext context)
    {
        var d = context.Diagnostics[0];
        if (!d.Properties.TryGetValue(UnreleasedAnalyzer.FixKey, out var fix) || fix is not ("dispose" or "unregister") ||
            !d.Properties.TryGetValue(UnreleasedAnalyzer.MemberKey, out var member) || member is null)
            return;
        var (verb, call) = fix == "unregister" ? ("Unregister", "Unregister(null)") : ("Dispose", "Dispose()");
        var root = await context.Document.GetSyntaxRootAsync(context.CancellationToken).ConfigureAwait(false);
        var type = root?.FindNode(d.Location.SourceSpan).Ancestors().OfType<ClassDeclarationSyntax>().FirstOrDefault();
        if (root is null || type is null) return;
        var stmt = ParseStatement($"{member}?.{call};");
        if (await OnUnload.AppendAsync(context.Document, type, stmt, context.CancellationToken).ConfigureAwait(false) is not { } changed) return;
        context.RegisterCodeFix(CodeAction.Create($"{verb} '{member}' in OnUnload", _ => Task.FromResult(changed), nameof(UnreleasedCodeFix)), d);
    }
}

/// <summary>Appends a statement to the class's OnUnload override, creating it when missing.</summary>
internal static class OnUnload
{
    /// <summary>The document with <paramref name="statement"/> at the end of the class's OnUnload override: the one in
    /// any part of a partial class in this file, else a new one in <paramref name="type"/> that first calls the base
    /// class's OnUnload when a class between it and Mod has one. Null when the override is in another file (no fix).</summary>
    public static async Task<Document?> AppendAsync(Document document, ClassDeclarationSyntax type, StatementSyntax statement, CancellationToken ct)
    {
        var root = await document.GetSyntaxRootAsync(ct).ConfigureAwait(false);
        var model = await document.GetSemanticModelAsync(ct).ConfigureAwait(false);
        if (root is null || model?.GetDeclaredSymbol(type, ct) is not { } symbol) return null;
        statement = statement.WithAdditionalAnnotations(Formatter.Annotation);
        if (Override(symbol) is { } own)
        {
            if (own.DeclaringSyntaxReferences.FirstOrDefault() is not { } at || at.SyntaxTree != root.SyntaxTree) return null;
            if (at.GetSyntax(ct) is not MethodDeclarationSyntax existing) return null;
            var body = existing.Body ?? Block(existing.ExpressionBody is { } eb ? new StatementSyntax[] { ExpressionStatement(eb.Expression) } : new StatementSyntax[0]);
            var updated = existing.WithBody(body.AddStatements(statement)).WithExpressionBody(null).WithSemicolonToken(default)
                .WithAdditionalAnnotations(Formatter.Annotation);
            return document.WithSyntaxRoot(root.ReplaceNode(existing, updated));
        }
        var callBase = false;
        for (var b = symbol.BaseType; b is not null && !(b.Name == "Mod" && b.ContainingNamespace?.ToDisplayString() == "Kiln"); b = b.BaseType)
            if (Override(b) is not null)
            {
                callBase = true;
                break;
            }
        var statements = callBase ? new[] { ParseStatement("base.OnUnload();"), statement } : new[] { statement };
        var method = MethodDeclaration(PredefinedType(Token(SyntaxKind.VoidKeyword)), "OnUnload")
            .WithModifiers(TokenList(Token(SyntaxKind.PublicKeyword), Token(SyntaxKind.OverrideKeyword)))
            .WithBody(Block(statements))
            .WithAdditionalAnnotations(Formatter.Annotation);
        return document.WithSyntaxRoot(root.ReplaceNode(type, type.AddMembers(method)));
    }

    private static IMethodSymbol? Override(INamedTypeSymbol type) =>
        type.GetMembers("OnUnload").OfType<IMethodSymbol>().FirstOrDefault(m => m.IsOverride && m.Parameters.Length == 0);
}
