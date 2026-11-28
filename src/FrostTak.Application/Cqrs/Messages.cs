namespace FrostTak.Application.Cqrs;

/// <summary>
/// Minimal, dependency-free CQRS contracts. Commands mutate state and are
/// handled by exactly one <see cref="ICommandHandler{TCommand,TResult}"/>;
/// queries are side-effect-free reads handled by one
/// <see cref="IQueryHandler{TQuery,TResult}"/>. Handlers are plain DI services,
/// so no mediator/reflection layer is needed — the read and write sides are
/// still separated by type, which is the point of CQRS.
/// </summary>
public interface ICommand<TResult>;

public interface IQuery<TResult>;

public interface ICommandHandler<in TCommand, TResult>
    where TCommand : ICommand<TResult>
{
    Task<TResult> HandleAsync(TCommand command, CancellationToken ct);
}

public interface IQueryHandler<in TQuery, TResult>
    where TQuery : IQuery<TResult>
{
    Task<TResult> HandleAsync(TQuery query, CancellationToken ct);
}
