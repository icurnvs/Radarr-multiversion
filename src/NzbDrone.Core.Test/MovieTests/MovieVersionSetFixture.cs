using System;
using System.Collections.Generic;
using System.Linq;
using FizzWare.NBuilder;
using FluentAssertions;
using FluentValidation;
using NUnit.Framework;
using NzbDrone.Core.CustomFormats;
using NzbDrone.Core.Datastore;
using NzbDrone.Core.Languages;
using NzbDrone.Core.MediaFiles;
using NzbDrone.Core.Movies;
using NzbDrone.Core.Movies.Collections;
using NzbDrone.Core.Profiles.Qualities;
using NzbDrone.Core.Qualities;
using NzbDrone.Core.Test.Framework;

namespace NzbDrone.Core.Test.MovieTests;

[TestFixture]
public class MovieVersionSetFixture : DbTest<MovieVersionSetService, MovieVersion>
{
    private IMovieRepository _movies;
    private QualityProfile _hd;
    private QualityProfile _uhd;

    [SetUp]
    public void Setup()
    {
        Mocker.GetMock<ICustomFormatService>().Setup(s => s.All()).Returns(new List<CustomFormat>());
        var profiles = Mocker.Resolve<QualityProfileRepository>();
        Mocker.SetConstant<IQualityProfileRepository>(profiles);
        _hd = profiles.Insert(Profile(Quality.Bluray1080p));
        _uhd = profiles.Insert(Profile(Quality.Bluray2160p));
        _movies = Mocker.Resolve<MovieRepository>();
        Mocker.SetConstant<IMovieRepository>(_movies);
    }

    private static QualityProfile Profile(Quality quality)
    {
        return new QualityProfile
        {
            Name = quality.Name,
            Items = Qualities.QualityFixture.GetDefaultQualities(quality),
            Cutoff = quality.Id,
            UpgradeAllowed = true
        };
    }

    private MovieVersionSet Template()
    {
        return new MovieVersionSet
        {
            Name = " Two cuts ",
            Versions = new List<MovieVersion>
            {
                new() { Label = "Theatrical", Cut = "Theatrical", Resolution = 1080, QualityProfileId = _hd.Id, IsDefault = true },
                new() { Label = "Director UHD", Cut = "Director's Cut", Resolution = 2160, QualityProfileId = _uhd.Id, Monitored = false }
            }
        };
    }

    private Movie NewMovie(int tmdbId, MovieVersionSet set = null, AddMovieMethod method = AddMovieMethod.Manual)
    {
        var metadata = Db.Insert(Builder<MovieMetadata>.CreateNew().With(m => m.TmdbId = tmdbId).BuildNew());
        return Builder<Movie>.CreateNew()
            .With(m => m.MovieMetadataId = metadata.Id)
            .With(m => m.Path = "/movies/" + tmdbId)
            .With(m => m.QualityProfileId = _uhd.Id)
            .With(m => m.AddOptions = new AddMovieOptions { MovieVersionSetId = set?.Id, MovieVersionSetRevision = set?.Revision, AddMethod = method })
            .BuildNew();
    }

    [TestCase(AddMovieMethod.Manual)]
    [TestCase(AddMovieMethod.List)]
    [TestCase(AddMovieMethod.Collection)]
    public void only_explicit_new_adds_use_the_set_and_every_movie_owns_its_rows(AddMovieMethod method)
    {
        var set = Subject.Save(Template());
        set.Name.Should().Be("Two cuts");
        var movies = new[] { NewMovie(1, null, method), NewMovie(2, set, method), NewMovie(3, set, method) };
        _movies.InsertMany(movies);
        var ordinary = _movies.Get(movies[0].Id);
        ordinary.Versions.Should().ContainSingle(v => v.IsDefault && !v.HasCriteria && v.QualityProfileId == _uhd.Id);
        foreach (var movie in movies.Skip(1))
        {
            var stored = _movies.Get(movie.Id);
            stored.QualityProfileId.Should().Be(_hd.Id);
            stored.Versions.Should().HaveCount(2);
            stored.Versions.Should().OnlyContain(v => v.MovieId == movie.Id && v.Revision == 1 && v.MovieFileId == null);
            stored.Versions.Single(v => v.IsDefault).Cut.Should().Be("Theatrical");
            stored.Versions.Single(v => !v.IsDefault).Monitored.Should().BeFalse();
        }

        movies.SelectMany(m => m.Versions).Select(v => v.Id).Should().OnlyHaveUniqueItems();
        Subject.Delete(set.Id, set.Revision);
        Subject.All().Should().BeEmpty();
        _movies.Get(movies[1].Id).Versions.Should().HaveCount(2);
    }

    [Test]
    public void bulk_preview_and_repeated_apply_preserve_existing_owner_default_and_file()
    {
        var movie = _movies.Insert(NewMovie(4));
        var primary = movie.Versions.Single();
        primary.Cut = "Directors.Cut";
        primary.Resolution = 2160;
        var service = Mocker.Resolve<MovieVersionService>();
        primary = service.Update(primary);
        var source = new MovieFile
        {
            MovieId = movie.Id,
            MovieVersionId = primary.Id,
            Quality = new QualityModel(Quality.Bluray2160p),
            Languages = new List<Language> { Language.English },
            RelativePath = "film.mkv",
            DateAdded = DateTime.UtcNow,
            Size = 100
        };
        var file = Mocker.Resolve<MediaFileRepository>().Replace(source, 0, primary.Revision);

        var set = Subject.Save(Template());
        var ids = new List<int> { movie.Id, movie.Id };
        var preview = Subject.Apply(set.Id, set.Revision, ids, true).Single();
        preview.Added.Should().ContainSingle(v => v.Cut == "Theatrical" && !v.IsDefault);
        preview.Skipped.Should().ContainSingle(v => v.Cut == "Director's Cut");
        _movies.Get(movie.Id).Versions.Should().ContainSingle();
        Subject.Apply(set.Id, set.Revision, ids, false).Single().Added.Should().ContainSingle(v => v.Id > 0);
        Subject.Apply(set.Id, set.Revision, ids, false).Single().Added.Should().BeEmpty();
        var stored = _movies.Get(movie.Id);
        stored.Versions.Should().HaveCount(2);
        stored.Versions.Single(v => v.IsDefault).MovieFileId.Should().Be(file.Id);
        stored.Versions.Single(v => v.IsDefault).Monitored.Should().BeTrue();
        stored.MovieFileId.Should().Be(file.Id);
    }

    [Test]
    public void stale_edits_deletes_previews_and_adds_cannot_use_outdated_criteria()
    {
        var initial = Subject.Save(Template());
        var edit = Subject.Get(initial.Id);
        edit.Name = "Revised";
        Subject.Save(edit).Revision.Should().Be(initial.Revision + 1);
        Assert.Throws<InvalidOperationException>(() => Subject.Save(initial));
        Assert.Throws<InvalidOperationException>(() => Subject.Delete(initial.Id, initial.Revision));
        Assert.Throws<InvalidOperationException>(() => Subject.Apply(initial.Id, initial.Revision, new List<int> { 1 }, false));
        Assert.Throws<ValidationException>(() => _movies.InsertMany(new[] { NewMovie(5), NewMovie(6, initial) }));
        _movies.All().Should().BeEmpty();
        AllStoredModels.Should().BeEmpty();
    }

    [Test]
    public void referenced_sets_and_profiles_are_protected()
    {
        var set = Subject.Save(Template());
        Subject.UsesProfile(_uhd.Id).Should().BeTrue();
        Db.Insert(Builder<MovieCollection>.CreateNew().With(c => c.MovieVersionSetId = set.Id).BuildNew());
        Assert.Throws<InvalidOperationException>(() => Subject.Delete(set.Id, set.Revision));
        Subject.Get(set.Id).Versions.Should().HaveCount(2);
    }

    [Test]
    public void reject_duplicate_aliases_invalid_profiles_and_missing_or_multiple_defaults()
    {
        var set = Template();
        set.Versions.Last().IsDefault = true;
        Assert.Throws<ArgumentException>(() => Subject.Save(set));
        set.Versions.ForEach(v => v.IsDefault = false);
        Assert.Throws<ArgumentException>(() => Subject.Save(set));
        set = Template();
        set.Versions.Last().QualityProfileId = _hd.Id;
        Assert.Throws<ArgumentException>(() => Subject.Save(set));
        set = Template();
        set.Versions.Add(new MovieVersion { Label = "Another", Cut = "Directors.Cut", Resolution = 2160, QualityProfileId = _uhd.Id });
        Assert.Throws<ArgumentException>(() => Subject.Save(set));
        Subject.All().Should().BeEmpty();
        Assert.Throws<ModelNotFoundException>(() => Subject.Get(999));
    }
}
