using Soulseek;

namespace Sockseek.Core.Services;

public static class PeerConnectionFailure
{
    public const string Code = "peer-unreachable";
    public const string Message = "Could not connect to this user. Their listening port or yours may be closed.";

    /// <summary>
    /// Whether no connection to the peer could be made, directly or through the
    /// server. Failures on an established connection have their own derived types.
    /// </summary>
    public static bool Matches(Exception? exception)
    {
        for (; exception is not null; exception = exception.InnerException)
            if (exception.GetType() == typeof(ConnectionException))
                return true;
        return false;
    }
}
