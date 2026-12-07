namespace TaskForge.Browser.Api.Security;

public static class BrowserSessionAccessPolicy
{
    public static bool CanCreate(bool readOnly, bool callerAuthenticated, string? accessToken)
        => readOnly || (callerAuthenticated && !string.IsNullOrWhiteSpace(accessToken));

    public static bool CanUse(
        bool sessionOwnerIsAuthenticated,
        string sessionOwnerKey,
        bool callerIsAuthenticated,
        string callerOwnerKey)
    {
        if (!sessionOwnerIsAuthenticated)
        {
            return true;
        }

        return callerIsAuthenticated
            && string.Equals(sessionOwnerKey, callerOwnerKey, StringComparison.Ordinal);
    }
}
