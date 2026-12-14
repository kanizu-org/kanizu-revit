using System;

namespace RevitGeoSuite.SharedUI.Shell;

/// <summary>
/// A handler failure with a stable machine-readable <see cref="Code"/> the client can branch on. The bridge
/// sends the code in place of <c>HANDLER_ERROR</c>; the message stays as text for clients that do not know it.
/// </summary>
public sealed class RpcFailureException : Exception
{
    public RpcFailureException(string code, string message, Exception? innerException = null)
        : base(message, innerException)
    {
        if (string.IsNullOrWhiteSpace(code))
        {
            throw new ArgumentException("A failure code is required.", nameof(code));
        }

        Code = code;
    }

    public string Code { get; }
}
