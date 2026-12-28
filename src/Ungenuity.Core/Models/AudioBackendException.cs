namespace Ungenuity.Core.Models;

/// <summary>
/// Platform-agnostic exception thrown by OS audio backends when endpoint or DSP operations fail.
/// </summary>
public sealed class AudioBackendException : Exception
{
    public AudioBackendException(string message, int? errorCode = null)
        : base(message)
    {
        ErrorCode = errorCode;
    }

    public AudioBackendException(string message, Exception? innerException, int? errorCode = null)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
    }

    public int? ErrorCode { get; }
}
