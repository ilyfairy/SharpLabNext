using SharpLabNext.Contracts;

namespace SharpLabNext.Worker.Lisp;

/// <summary>What the sandboxed DotCL compiler returns for one request.</summary>
public sealed record LispCompilerResponse(int CompilerProcessId, bool CompilationSucceeded, bool EmitSucceeded, byte[] Fasl, IReadOnlyList<Diagnostic> Diagnostics);
