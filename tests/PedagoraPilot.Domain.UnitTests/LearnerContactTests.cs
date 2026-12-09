using FluentAssertions;
using PedagoraPilot.Domain.Common;
using PedagoraPilot.Domain.Learning;
using PedagoraPilot.Domain.Learning.Events;
using Xunit;

namespace PedagoraPilot.Domain.UnitTests;
public sealed class LearnerContactTests
{
    [Fact]
    public void Contact_update_preserves_identity_and_raises_tenant_event()
    {
        var org = Guid.NewGuid();
        var p = Person.Create("Test", "Learner", "test@example.test", null, null);
        var birth = new DateOnly(2000, 1, 1);
        p.UpdateLearnerContact(" 0600000000 ", birth, org);
        p.Phone.Should().Be("0600000000");
        p.BirthDate.Should().Be(birth);
        p.Email.Should().Be("test@example.test");
        p.FirstName.Should().Be("Test");
        p.LastName.Should().Be("Learner");
        p.DomainEvents.OfType<LearnerContactUpdatedDomainEvent>().Should().ContainSingle(x => x.OrganizationId == org);
        p.UpdateLearnerContact("0600000000", birth, org);
        p.DomainEvents.OfType<LearnerContactUpdatedDomainEvent>().Should().ContainSingle();
    }

    [Fact]
    public void Contact_update_validates_before_mutating()
    {
        var p = Person.Create("Test", "Learner", "test@example.test", "123", null);
        var action = () => p.UpdateLearnerContact("456", DateOnly.FromDateTime(DateTime.UtcNow.AddDays(1)), Guid.NewGuid());
        action.Should().Throw<DomainException>().Which.ErrorKey.Should().Be("LEARNER_CONTACT_BIRTH_DATE_INVALID");
        p.Phone.Should().Be("123");
        p.DomainEvents.OfType<LearnerContactUpdatedDomainEvent>().Should().BeEmpty();
    }

    [Fact]
    public void Contact_update_can_clear_optional_fields()
    {
        var p = Person.Create("Test", "Learner", "test@example.test", "123", new DateOnly(2000, 1, 1));
        p.UpdateLearnerContact(null, null, Guid.NewGuid());
        p.Phone.Should().BeNull();
        p.BirthDate.Should().BeNull();
        p.Email.Should().Be("test@example.test");
    }
}
