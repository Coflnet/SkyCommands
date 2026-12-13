using System;
using Coflnet.Sky.Core;

namespace Coflnet.Sky.Commands;

/// <summary>
/// Minimal view of a websocket connection needed by <see cref="LiveUpdateService"/> (seam for tests).
/// </summary>
public interface ILiveUpdateConnection
{
    /// <summary>Sends a message to the client.</summary>
    void SendBack(MessageData data);

    /// <summary>
    /// Registers a callback that is invoked before the connection closes. On an already closed connection it runs
    /// immediately, and it may run more than once, so it has to be idempotent.
    /// </summary>
    void RegisterCloseHandler(Action onClose);
}
