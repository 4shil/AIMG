using Beutl.Api.Objects;

namespace Beutl.Api;

public partial class BeutlApiApplication
{
    public Task<AuthenticatedUser> SignInWithGoogleAsync(CancellationToken cancellationToken)
        => SignInUnavailable(cancellationToken);

    public Task<AuthenticatedUser> SignInWithGitHubAsync(CancellationToken cancellationToken)
        => SignInUnavailable(cancellationToken);

    public Task<AuthenticatedUser> SignInAsync(CancellationToken cancellationToken)
        => SignInUnavailable(cancellationToken);

    private static Task<AuthenticatedUser> SignInUnavailable(CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();
        return Task.FromException<AuthenticatedUser>(
            new InvalidOperationException("AIMG does not offer sign-in, sign-up, or OAuth login."));
    }

    internal async Task<AuthenticatedUser> RunInteractiveAuthenticationAsync(
        Func<CancellationToken, Task<AuthenticatedUser>> authenticate,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(authenticate);
        cancellationToken.ThrowIfCancellationRequested();
        long authenticationAttempt = BeginAuthenticationAttempt();

        AuthenticatedUser user = await authenticate(cancellationToken);
        ArgumentNullException.ThrowIfNull(user);
        using (await Lock.LockAsync(cancellationToken))
        {
            CommitAuthenticatedUser(user, authenticationAttempt, persist: true, cancellationToken);
        }
        return user;
    }
}
