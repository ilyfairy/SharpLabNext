using SharpLabNext.LanguageWorker.Sdk;
using SharpLabNext.WorkerHost;

namespace SharpLabNext.Worker.Lisp.Tests;

public sealed class CompilerChildClientTests
{
    private static readonly CompilerChildOptions Options = new("DotCL", "sandbox");

    [Fact]
    public async Task TheWorkerErrorTheChildReportedIsRaisedAgain()
    {
        var runner = new ReportingRunner(new CompilerChildReportedException(CompilerChildFailureKind.CompilerFailure, "Busy.", "compiler-capacity-exhausted", 429));

        var exception = await Assert.ThrowsAsync<LanguageWorkerRequestException>(() => CompilerChildClient.RunAsync<object, object>(runner, "child", new object(), TimeSpan.FromSeconds(5), Options, TestContext.Current.CancellationToken));

        Assert.Equal("compiler-capacity-exhausted", exception.Code);
        Assert.Equal(429, exception.StatusCode);
    }

    // A sandboxed child can run user code, so a malformed code or a non-error status falls back to the failure kind.
    [Theory]
    [InlineData("Not A Code", 429)]
    [InlineData("compiler-capacity-exhausted", 200)]
    public async Task AMalformedReportedErrorFallsBackToTheFailureKind(string code, int statusCode)
    {
        var runner = new ReportingRunner(new CompilerChildReportedException(CompilerChildFailureKind.CompilerFailure, "Failed.", code, statusCode));

        var exception = await Assert.ThrowsAsync<LanguageWorkerRequestException>(() => CompilerChildClient.RunAsync<object, object>(runner, "child", new object(), TimeSpan.FromSeconds(5), Options, TestContext.Current.CancellationToken));

        Assert.Equal("compiler-failure", exception.Code);
        Assert.Equal(503, exception.StatusCode);
    }

    private sealed class ReportingRunner(Exception failure) : ICompilerProcessRunner
    {
        public Task<TResponse> RunAsync<TRequest, TResponse>(string childArgument, TRequest request, TimeSpan timeout, CancellationToken cancellationToken)
            where TRequest : class
            where TResponse : class => Task.FromException<TResponse>(failure);
    }
}
