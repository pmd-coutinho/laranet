using System.Collections.Generic;
using System.Collections.Immutable;
using Microsoft.CodeAnalysis;
using Microsoft.CodeAnalysis.Diagnostics;
using Microsoft.CodeAnalysis.Operations;

namespace LaraNet.Generators.Queue;

/// <summary>
/// LN233: a <c>PendingDispatch</c>, <c>PendingChain</c> or <c>PendingBatch</c> used as a statement, or assigned to a
/// discard, is never sent. Laravel's <c>dispatch($job);</c> queues the job when the <c>PendingDispatch</c> is
/// destroyed; LaraNet sends it when it is awaited (or <c>SendAsync</c>/<c>DispatchAsync</c> is called), so a bare
/// statement queues nothing. Inside an async method CS4014 does not fire for these types, and in a method that is
/// not async nothing would warn at all.
/// </summary>
[DiagnosticAnalyzer(LanguageNames.CSharp)]
public sealed class UnsentDispatchAnalyzer : DiagnosticAnalyzer
{
    internal static readonly DiagnosticDescriptor NotSent = new("LN233", "Dispatch is never sent",
        "This {0} is never sent, so nothing is queued: await it, or call {1}",
        "LaraNet.Queue", DiagnosticSeverity.Warning, isEnabledByDefault: true);

    private static readonly string[] Pending =
    [
        "LaraNet.Core.Queue.PendingDispatch",
        "LaraNet.Core.Queue.PendingChain",
        "LaraNet.Core.Queue.PendingBatch",
    ];

    public override ImmutableArray<DiagnosticDescriptor> SupportedDiagnostics => [NotSent];

    public override void Initialize(AnalysisContext context)
    {
        context.ConfigureGeneratedCodeAnalysis(GeneratedCodeAnalysisFlags.None);
        context.EnableConcurrentExecution();
        context.RegisterCompilationStartAction(start =>
        {
            var types = new List<INamedTypeSymbol>();
            foreach (var name in Pending)
            {
                if (start.Compilation.GetTypeByMetadataName(name) is { } found)
                    types.Add(found);
            }
            if (types.Count == 0)
                return;
            start.RegisterOperationAction(operation =>
            {
                var statement = (IExpressionStatementOperation)operation.Operation;
                var value = statement.Operation switch
                {
                    ISimpleAssignmentOperation { Target: IDiscardOperation } discard => discard.Value,
                    var other => other,
                };
                if (value.Type is not INamedTypeSymbol type || !types.Exists(t => SymbolEqualityComparer.Default.Equals(t, type)))
                    return;
                var send = type.Name == "PendingDispatch" ? "SendAsync()" : "DispatchAsync()";
                operation.ReportDiagnostic(Diagnostic.Create(NotSent, statement.Syntax.GetLocation(), type.Name, send));
            }, OperationKind.ExpressionStatement);
        });
    }
}
