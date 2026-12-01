namespace Sessions.Domain.Models;

/// <summary>
/// A parachute size a swimmer saved to pick from when logging. A timed swim copies the dimensions and keeps no reference, so editing
/// or deleting a size never changes a logged swim.
/// </summary>
public class ParachuteSize
{
    public Guid Id { get; set; }

    public Guid OwnerId { get; set; }

    public string Name { get; set; } = "";

    /// <summary><see cref="Name"/> in the form it is compared in, so a swimmer's names are unique ignoring case.</summary>
    public string NormalizedName { get; set; } = "";

    public decimal WidthCm { get; set; }

    public decimal HeightCm { get; set; }
}
