import Movie from 'Movie/Movie';
import translate from 'Utilities/String/translate';
import { getVersionProgress } from './versionStatus';

function getVersionSummary(movie: Movie) {
  const { total, available, missing, cutoff, unassigned } =
    getVersionProgress(movie);
  const parts = [
    total
      ? translate('VersionActiveProgress', { total, available })
      : translate('VersionPausedAll'),
  ];

  if (!movie.monitored) {
    parts.push(translate('VersionParentPaused'));
  }
  if (missing) {
    parts.push(translate('VersionMissingCount', { count: missing }));
  }
  if (cutoff) {
    parts.push(translate('VersionCutoffCount', { count: cutoff }));
  }
  if (unassigned) {
    parts.push(translate('VersionUnassignedCount', { count: unassigned }));
  }

  return parts.join(' · ');
}

export default getVersionSummary;
