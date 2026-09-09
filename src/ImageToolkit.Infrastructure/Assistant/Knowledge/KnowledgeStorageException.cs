namespace ImageToolkit.Infrastructure.Assistant.Knowledge;

/// <summary>A local storage failure which the assistant UI must isolate from image processing.</summary>
public sealed class KnowledgeStorageException(string message, Exception? innerException = null)
    : IOException(message, innerException);
