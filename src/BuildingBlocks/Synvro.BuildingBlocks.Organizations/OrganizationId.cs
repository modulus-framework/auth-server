namespace Synvro.BuildingBlocks.Organizations;

/// <summary>Identifier of an organization (UUIDv7). The only source of an organization id is <see cref="IOrganizationContext"/>, never a request body.</summary>
public readonly record struct OrganizationId
{
    public OrganizationId(Guid value)
    {
        if (value == Guid.Empty)
        {
            throw new ArgumentException("An organization id cannot be empty.", nameof(value));
        }

        Value = value;
    }

    public Guid Value { get; }

    public static OrganizationId New() => new(Guid.CreateVersion7());

    public static OrganizationId Parse(string text) => new(Guid.Parse(text));

    public override string ToString() => Value.ToString("D");
}
