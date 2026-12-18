import Command from 'Commands/Command';
import { MOVIE_SEARCH } from 'Commands/commandNames';
import Movie, { MovieVersion } from 'Movie/Movie';

export type WantedView = 'missing' | 'cutoffunmet';

export function getWantedVersions(
  movie: Movie,
  view: WantedView
): MovieVersion[] {
  const { versions = [], wantedVersionIds } = movie;
  const key = view === 'missing' ? 'wantedMissing' : 'wantedCutoff';
  return versions.filter(
    (version) =>
      version.monitored &&
      !version.needsReview &&
      (wantedVersionIds ? wantedVersionIds.includes(version.id) : version[key])
  );
}

// A selected movie can appear in both Wanted views. Preserve the exact subset
// represented by the current page when submitting a single bulk command.
export function getVersionSearch(
  movies: Movie[],
  movieIds: number[],
  filter: string
) {
  if (filter !== 'missing' && filter !== 'wanted' && filter !== 'cutoffunmet') {
    return { movieIds };
  }

  const selection = new Set(movieIds);
  const targets: number[] = [];
  const movieVersionIds: number[] = [];

  movies.forEach((movie) => {
    if (!selection.has(movie.id) || !movie.monitored) {
      return;
    }

    const versions = getWantedVersions(
      movie,
      filter === 'cutoffunmet' ? 'cutoffunmet' : 'missing'
    );
    if (versions.length) {
      targets.push(movie.id);
      movieVersionIds.push(...versions.map((v) => v.id));
    }
  });

  return { movieIds: targets, movieVersionIds };
}

export function isVersionSearching(
  executingCommands: Command[],
  movieId: number,
  versionId?: number
) {
  return executingCommands.some(({ name, body }) => {
    return (
      name === MOVIE_SEARCH &&
      body.movieIds?.includes(movieId) &&
      (!versionId ||
        ((!body.movieVersionId || body.movieVersionId === versionId) &&
          (!body.movieVersionIds || body.movieVersionIds.includes(versionId))))
    );
  });
}

export function getVersionProgress(movie: Movie) {
  const { statistics, versions = [] } = movie;
  const active = versions.filter((v) => v.monitored);
  return {
    total: statistics?.monitoredVersionCount ?? active.length,
    available:
      statistics?.availableMonitoredVersionCount ??
      active.filter((v) => v.movieFileId && !v.needsReview).length,
    missing:
      statistics?.missingVersionCount ??
      active.filter((v) => v.wantedMissing).length,
    cutoff:
      statistics?.cutoffUnmetVersionCount ??
      active.filter((v) => v.wantedCutoff).length,
    unassigned: statistics?.unassignedFileCount ?? 0,
  };
}
