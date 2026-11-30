namespace FuaPay.Web.BuildingBlocks.Application;

public interface IApplicationTransaction
{
    Task<T> ExecuteAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken = default);

    Task<T> ExecuteTopLevelAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException(
            "This application transaction implementation does not support explicit top-level ownership.");

    Task<T> ExecuteWithCommitReadbackAsync<T>(
        Func<CancellationToken, Task<T>> operation,
        CancellationToken cancellationToken = default) =>
        throw new InvalidOperationException(
            "This application transaction implementation does not support commit readback.");
}

public sealed class ApplicationCommitOutcomeUnknownException(Exception innerException) :
    Exception("The database commit outcome must be read back.", innerException);
