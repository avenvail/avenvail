using System.Reflection;
using Xunit.Abstractions;
using Xunit.Sdk;

[assembly: TestFramework("Avenvail.Tests.ShardedTestFramework", "Avenvail.Tests")]

namespace Avenvail.Tests;

/// <summary>Runs one slice of the test methods when AVENVAIL_TEST_SHARD is set, such as "2/3"; all of them otherwise.</summary>
public sealed class ShardedTestFramework(IMessageSink messageSink) : XunitTestFramework(messageSink)
{
    public const string Variable = "AVENVAIL_TEST_SHARD";

    protected override ITestFrameworkDiscoverer CreateDiscoverer(IAssemblyInfo assemblyInfo) =>
        new Discoverer(assemblyInfo, SourceInformationProvider, DiagnosticMessageSink);

    protected override ITestFrameworkExecutor CreateExecutor(AssemblyName assemblyName) =>
        new Executor(assemblyName, SourceInformationProvider, DiagnosticMessageSink);

    internal static (int Index, int Count)? Parse(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return null;
        }
        var parts = value.Split('/');
        if (parts.Length == 2 && int.TryParse(parts[0], out var index) && int.TryParse(parts[1], out var count)
            && index >= 1 && index <= count)
        {
            return (index, count);
        }
        throw new InvalidOperationException($"{Variable} is '{value}'; expected index/count, such as 2/3.");
    }

    /// <summary>Stable across runs and machines, unlike string.GetHashCode.</summary>
    internal static bool Includes((int Index, int Count)? shard, string testMethod)
    {
        if (shard is not { } s)
        {
            return true;
        }
        var hash = 2166136261;
        foreach (var c in testMethod)
        {
            hash = (hash ^ c) * 16777619;
        }
        return hash % (uint)s.Count == (uint)(s.Index - 1);
    }

    private sealed class Discoverer(IAssemblyInfo assemblyInfo, ISourceInformationProvider sourceProvider, IMessageSink diagnosticMessageSink)
        : XunitTestFrameworkDiscoverer(assemblyInfo, sourceProvider, diagnosticMessageSink)
    {
        private readonly (int Index, int Count)? _shard = Parse(Environment.GetEnvironmentVariable(Variable));

        protected override bool FindTestsForMethod(ITestMethod testMethod, bool includeSourceInformation, IMessageBus messageBus, ITestFrameworkDiscoveryOptions discoveryOptions) =>
            !Includes(_shard, $"{testMethod.TestClass.Class.Name}.{testMethod.Method.Name}")
            || base.FindTestsForMethod(testMethod, includeSourceInformation, messageBus, discoveryOptions);
    }

    private sealed class Executor(AssemblyName assemblyName, ISourceInformationProvider sourceProvider, IMessageSink diagnosticMessageSink)
        : XunitTestFrameworkExecutor(assemblyName, sourceProvider, diagnosticMessageSink)
    {
        protected override ITestFrameworkDiscoverer CreateDiscoverer() =>
            new Discoverer(AssemblyInfo, SourceInformationProvider, DiagnosticMessageSink);
    }
}
