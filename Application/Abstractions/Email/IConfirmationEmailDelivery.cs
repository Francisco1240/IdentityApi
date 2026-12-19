namespace Application.Abstractions.Email;

public interface IConfirmationEmailDelivery
{
    Task<ConfirmationEmailDeliveryOutcome> SendReservedAsync(Guid jobId, Guid lockId, CancellationToken stoppingToken);
}
