namespace CryptoScanner.Core.Enums;

/// <summary>
/// Which move of the watched coin a pause rule reacts to, and with it which side it pauses.
/// </summary>
public enum CryptoPauseDirection
{
    /// <summary>The range between high and low over the window, in either direction; pauses long and short (the original rule).</summary>
    Both = 0,

    /// <summary>The fall from the highest high of the window to the latest close; pauses only long.</summary>
    Down = 1,

    /// <summary>The rise from the lowest low of the window to the latest close; pauses only short.</summary>
    Up = 2,
}
