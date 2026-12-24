using Domain.Shared;

namespace Application.Abstractions.Email;

public interface IConfirmationEmailScheduler
{
    Task<Result> ScheduleResendAsync(string email, CancellationToken cancellationToken);
}
