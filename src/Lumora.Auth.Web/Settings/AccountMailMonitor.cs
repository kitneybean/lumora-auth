namespace Lumora.Auth.Web.Settings;

public enum AccountMailState { NotConfigured, AcceptedByRelay, Failed }

/// <summary>Operator-only observation. Does not retain a recipient, token, or message body.</summary>
public sealed record AccountMailAttempt(AccountMailState State, DateTimeOffset AtUtc, string? FailureType = null);

public sealed class AccountMailMonitor
{
    private AccountMailAttempt? _latest;
    public AccountMailAttempt? Latest => Volatile.Read(ref _latest);

    public async Task<AccountMailAttempt> ObserveAsync(bool configured, Func<Task> send)
    {
        var state = AccountMailState.NotConfigured;
        string? failureType = null;
        if (configured)
        {
            try
            {
                await send();
                state = AccountMailState.AcceptedByRelay;
            }
            catch (Exception ex)
            {
                state = AccountMailState.Failed;
                failureType = ex.GetType().Name;
            }
        }

        var result = new AccountMailAttempt(state, DateTimeOffset.UtcNow, failureType);
        Interlocked.Exchange(ref _latest, result);
        return result;
    }
}
