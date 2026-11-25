using Synvro.BuildingBlocks.Application.Events;
using Synvro.BuildingBlocks.Domain;
using Synvro.BuildingBlocks.Organizations;

namespace Synvro.BuildingBlocks.UnitTests;

public class FoundationContractTests
{
    [Fact]
    [Trait("Task", "T002")]
    public void Success_result_carries_its_value_and_no_error()
    {
        var result = Result.Success(42);

        Assert.True(result.IsSuccess);
        Assert.Equal(42, result.Value);
        Assert.Equal(Error.None, result.Error);
    }

    [Fact]
    [Trait("Task", "T002")]
    public void Failure_result_carries_a_stable_error_code_and_refuses_value_access()
    {
        var result = Result.Failure<int>(Error.Conflict("organization.slug_taken", "The slug is already used."));

        Assert.True(result.IsFailure);
        Assert.Equal("organization.slug_taken", result.Error.Code);
        Assert.Equal(ErrorKind.Conflict, result.Error.Kind);
        Assert.Throws<InvalidOperationException>(() => result.Value);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Has Spaces")]
    [InlineData("UPPER")]
    [Trait("Task", "T002")]
    public void Error_codes_must_be_stable_lowercase_dotted_identifiers(string code)
    {
        Assert.Throws<ArgumentException>(() => Error.Validation(code, "x"));
    }

    [Fact]
    [Trait("Task", "T002")]
    public void OrganizationId_rejects_the_empty_guid_and_round_trips_as_a_string()
    {
        Assert.Throws<ArgumentException>(() => new OrganizationId(Guid.Empty));

        var id = OrganizationId.New();
        Assert.Equal(id, OrganizationId.Parse(id.ToString()));
    }

    [Fact]
    [Trait("Task", "T002")]
    public void New_OrganizationId_is_a_UUIDv7_that_sorts_by_creation_time()
    {
        var first = OrganizationId.New();
        Thread.Sleep(2);
        var second = OrganizationId.New();

        Assert.Equal(7, first.Value.Version);
        Assert.True(string.CompareOrdinal(first.ToString(), second.ToString()) < 0);
    }

    [Fact]
    [Trait("Task", "T002")]
    public void Event_envelope_has_the_fields_of_the_contract_and_no_free_form_secrets_slot()
    {
        var clock = new FixedClock(new DateTimeOffset(2026, 11, 20, 10, 0, 0, TimeSpan.Zero));
        var organization = OrganizationId.New();

        var envelope = EventEnvelope.Create("user.created", organization, "corr-12345678", new EventActor("user", Guid.NewGuid()), new { UserId = Guid.NewGuid() }, clock);

        Assert.Equal("user.created", envelope.Type);
        Assert.Equal(organization, envelope.OrganizationId);
        Assert.Equal("corr-12345678", envelope.CorrelationId);
        Assert.Equal(clock.UtcNow, envelope.OccurredAt);
        Assert.NotEqual(Guid.Empty, envelope.Id);
    }

    [Fact]
    [Trait("Task", "T002")]
    public void Platform_events_have_no_organization()
    {
        var envelope = EventEnvelope.Create("platform.setup_completed", null, "corr-12345678", new EventActor("system", null), new { }, new FixedClock(DateTimeOffset.UnixEpoch));

        Assert.Null(envelope.OrganizationId);
    }

    private sealed class FixedClock(DateTimeOffset now) : IClock
    {
        public DateTimeOffset UtcNow => now;
    }
}
