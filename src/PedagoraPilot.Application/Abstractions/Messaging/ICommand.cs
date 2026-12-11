using DomainRelay.Abstractions;

namespace PedagoraPilot.Application.Abstractions.Messaging;
public interface ITransactionalRequest;
// Opt in only for commands whose cross-row invariants require predicate isolation.
public interface ISerializableTransactionalRequest : ITransactionalRequest;
public interface ICommand<out TResponse> : IRequest<TResponse>, ITransactionalRequest;
public interface IQuery<out TResponse> : IRequest<TResponse>;
