using PedagoraPilot.Application.Abstractions.Messaging;
using PedagoraPilot.Application.Catalog.Referentials;
using PedagoraPilot.Application.Training.Cohorts;
using Xunit;

namespace PedagoraPilot.Application.UnitTests;

public sealed class ReferentialTransactionPolicyTests
{
    [Theory]
    [InlineData(typeof(CreateReferentialVersionCommand))]
    [InlineData(typeof(PublishReferentialVersionCommand))]
    [InlineData(typeof(ArchiveReferentialVersionCommand))]
    [InlineData(typeof(CreateCohortCommand))]
    public void Lifecycle_commands_require_serializable_transaction(Type command)
        => Assert.True(typeof(ISerializableTransactionalRequest).IsAssignableFrom(command));
}
