using System.Text;
using Microsoft.AspNetCore.WebUtilities;

namespace Lumora.Auth.Web.Security;

public static class AccountLinkToken
{
    public static bool TryDecode(string? encoded, out string token)
    {
        token = "";
        if (string.IsNullOrWhiteSpace(encoded))
            return false;

        try
        {
            token = Encoding.UTF8.GetString(WebEncoders.Base64UrlDecode(encoded));
            return !string.IsNullOrWhiteSpace(token);
        }
        catch (FormatException)
        {
            return false;
        }
    }
}
