namespace DesktopToolbox.DeskLink;

/// <summary>Enables pairing only for explicitly selected builds.</summary>
public static class FilelessPairingAvailability
{
    public static void EnsureCompletionAvailable()
    {
#if !FILELESS_PAIRING_ISOLATED_TEST && !NIAN_PRODUCT_FILELESS_PAIRING
        throw new NotSupportedException("Fileless pairing is unavailable until transaction recovery and end-to-end validation are complete.");
#endif
    }
}
