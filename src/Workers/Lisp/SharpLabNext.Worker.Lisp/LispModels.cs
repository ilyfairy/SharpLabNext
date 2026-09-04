using SharpLabNext.Contracts;

namespace SharpLabNext.Worker.Lisp;

public sealed record LispCompilerResponse(int CompilerProcessId, bool CompilationSucceeded, bool EmitSucceeded, byte[] Fasl, IReadOnlyList<Diagnostic> Diagnostics);

public class LispWorkerException(string message, Exception? innerException = null) : Exception(message, innerException);

public sealed class LispBuildRequestValidationException(string message) : LispWorkerException(message);

public sealed class LispReferenceSetUnavailableException(string message) : LispWorkerException(message);

public sealed class LispCompilerFailureException(string message, Exception? innerException = null) : LispWorkerException(message, innerException);

public sealed class LispBuildOutputLimitExceededException(string message) : LispWorkerException(message);
