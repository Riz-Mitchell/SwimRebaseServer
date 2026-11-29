using Sessions.Application.Services;

namespace SwimRebase.Tests.Sessions;

public class ParachuteSizeServiceTests
{
    private static readonly Guid User = Guid.NewGuid();

    private static (ParachuteSizeService Service, InMemoryParachuteSizeRepository Repo) Build()
    {
        var repo = new InMemoryParachuteSizeRepository();
        return (new ParachuteSizeService(repo, new NoOpUnitOfWork()), repo);
    }

    private static ParachuteSizeRequest Request(string? name = "Small", decimal width = 20, decimal height = 20) => new(name, width, height);

    [Fact]
    public async Task A_saved_size_is_listed_with_its_trimmed_name_and_area()
    {
        var (service, _) = Build();

        await service.CreateAsync(User, Request("  Small  ", 30, 20), default);

        var size = Assert.Single(await service.ListAsync(User, default));
        Assert.Equal(("Small", 30m, 20m, 600m), (size.Name, size.WidthCm, size.HeightCm, size.AreaCm2));
    }

    [Theory]
    [InlineData(null, 20, 20, "name is required")]
    [InlineData("   ", 20, 20, "name is required")]
    [InlineData("12345678901234567890123456789012345678901", 20, 20, "name can be at most 40")]
    [InlineData("Small", 0, 20, "widthCm must be > 0")]
    [InlineData("Small", 20, 20.555, "heightCm can have at most 2 decimal places")]
    [InlineData("Small", 1000000, 20, "widthCm can be at most")]
    public async Task An_unusable_size_is_rejected_and_not_saved(string? name, double width, double height, string problem)
    {
        var (service, repo) = Build();

        var ex = await Assert.ThrowsAsync<InvalidParachuteSizeException>(() => service.CreateAsync(User, Request(name, (decimal)width, (decimal)height), default));

        Assert.Contains(ex.Problems, p => p.Contains(problem));
        Assert.Empty(repo.Sizes);
    }

    [Fact]
    public async Task Names_are_unique_for_each_swimmer_ignoring_case()
    {
        var (service, repo) = Build();
        await service.CreateAsync(User, Request("Small"), default);
        var large = await service.CreateAsync(User, Request("Large", 40, 40), default);

        await Assert.ThrowsAsync<InvalidParachuteSizeException>(() => service.CreateAsync(User, Request(" SMALL "), default));
        await Assert.ThrowsAsync<InvalidParachuteSizeException>(() => service.UpdateAsync(User, large.Id, Request("small"), default));
        await service.CreateAsync(Guid.NewGuid(), Request("Small"), default);

        Assert.Equal(3, repo.Sizes.Count);
        Assert.Equal("Large", repo.Sizes.Single(s => s.Id == large.Id).Name);
    }

    [Fact]
    public async Task A_size_can_be_edited_keeping_its_name_and_then_deleted()
    {
        var (service, repo) = Build();
        var saved = await service.CreateAsync(User, Request("Small"), default);

        var updated = await service.UpdateAsync(User, saved.Id, Request("small", 25, 25), default);

        Assert.Equal(("small", 625m), (updated!.Name, updated.AreaCm2));
        Assert.True(await service.DeleteAsync(User, saved.Id, default));
        Assert.Empty(repo.Sizes);
    }

    [Fact]
    public async Task Another_swimmers_size_cannot_be_listed_updated_or_deleted()
    {
        var (service, repo) = Build();
        var saved = await service.CreateAsync(User, Request(), default);
        var stranger = Guid.NewGuid();

        Assert.Empty(await service.ListAsync(stranger, default));
        Assert.Null(await service.UpdateAsync(stranger, saved.Id, Request("Mine"), default));
        Assert.False(await service.DeleteAsync(stranger, saved.Id, default));
        Assert.Equal("Small", Assert.Single(repo.Sizes).Name);
    }

    [Fact]
    public async Task A_swimmer_can_save_only_so_many_sizes()
    {
        var (service, repo) = Build();
        for (var i = 0; i < ParachuteSizeService.MaxSizes; i++)
        {
            await service.CreateAsync(User, Request($"Size {i}"), default);
        }

        var ex = await Assert.ThrowsAsync<InvalidParachuteSizeException>(() => service.CreateAsync(User, Request("One more"), default));

        Assert.Contains(ex.Problems, p => p.Contains("up to 20"));
        Assert.Equal(ParachuteSizeService.MaxSizes, repo.Sizes.Count);
    }
}
