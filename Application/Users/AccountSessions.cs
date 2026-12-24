using Application.Abstractions.Identity;
using Application.Abstractions.Messaging;
using Application.Administration;
using Domain.Shared;

namespace Application.Users;

public sealed record CurrentAccountQuery : IQuery<AccountDetails>;
public sealed record AccountSessionsQuery(int Page) : IQuery<IReadOnlyList<SessionSummary>>;
public sealed record RevokeSessionsCommand(Guid? SessionId) : ICommand;

internal sealed class CurrentAccountHandler(IAccountSessions sessions) : IQueryHandler<CurrentAccountQuery, AccountDetails>
{
    public async ValueTask<Result<AccountDetails>> Handle(CurrentAccountQuery request, CancellationToken ct) =>
        await sessions.CurrentAsync(ct);
}

internal sealed class AccountSessionsHandler(IAccountSessions sessions)
    : IQueryHandler<AccountSessionsQuery, IReadOnlyList<SessionSummary>>
{
    public async ValueTask<Result<IReadOnlyList<SessionSummary>>> Handle(AccountSessionsQuery request, CancellationToken ct) =>
        request.Page is < 1 or > 100000
            ? ValidationResult<IReadOnlyList<SessionSummary>>.WithErrors([AdministrationErrors.InvalidPage])
            : await sessions.ListAsync(request.Page, ct);
}

internal sealed class RevokeSessionsHandler(IAccountSessions sessions) : ICommandHandler<RevokeSessionsCommand>
{
    public async ValueTask<Result> Handle(RevokeSessionsCommand request, CancellationToken ct) =>
        request.SessionId == Guid.Empty ? ValidationResult.WithErrors([AdministrationErrors.InvalidId]) :
            await sessions.RevokeAsync(request.SessionId, ct);
}
