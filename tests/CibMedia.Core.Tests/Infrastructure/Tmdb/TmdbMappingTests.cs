using CibMedia.Core.Infrastructure.Tmdb;
using CibMedia.Core.Tests.Fakes;
using TMDbLib.Objects.General;
using TMDbLib.Objects.Movies;
using TMDbLib.Objects.TvShows;
using Xunit;

namespace CibMedia.Core.Tests.Infrastructure.Tmdb;

public sealed class TmdbMappingTests : IDisposable
{
    private readonly TmdbClientSource _clients = new(new FakeApiKeys());
    private readonly TmdbArtwork _artwork;

    public TmdbMappingTests()
    {
        _artwork = new TmdbArtwork(_clients, new FakeCacheStore());
    }

    public void Dispose()
    {
        _artwork.Dispose();
        _clients.Dispose();
    }

    [Fact]
    public void A_movie_names_at_most_two_production_countries_and_shortens_the_us()
    {
        var movie = new Movie
        {
            Title = "The Matrix",
            ProductionCountries = [Country("AU", "Australia"), Country("US", "United States of America"), Country("DE", "Germany")],
        };

        Assert.Equal("Australia, USA", movie.ToDetails(_artwork).Countries);
    }

    [Fact]
    public void A_show_names_its_production_countries_not_its_origin_country()
    {
        var show = new TvShow
        {
            Name = "Game of Thrones",
            OriginCountry = ["US"],
            ProductionCountries = [Country("GB", "United Kingdom"), Country("US", "United States of America")],
        };

        Assert.Equal("United Kingdom, USA", show.ToDetails(_artwork).Countries);
    }

    [Fact]
    public void A_title_with_no_production_countries_names_none()
    {
        Assert.Null(new Movie { Title = "Untitled" }.ToDetails(_artwork).Countries);
    }

    private static ProductionCountry Country(string code, string name)
    {
        return new ProductionCountry { Iso_3166_1 = code, Name = name };
    }
}
