import React from 'react';
import { useSelector } from 'react-redux';
import ProgressBar from 'Components/ProgressBar';
import { kinds, sizes } from 'Helpers/Props';
import createMovieQueueItemsDetailsSelector, {
  MovieQueueDetails,
} from 'Movie/Index/createMovieQueueDetailsSelector';
import Movie from 'Movie/Movie';
import getVersionSummary from 'Movie/Versions/getVersionSummary';
import { getVersionProgress } from 'Movie/Versions/versionStatus';
import getProgressBarKind from 'Utilities/Movie/getProgressBarKind';
import translate from 'Utilities/String/translate';
import styles from './MovieIndexProgressBar.css';

interface MovieIndexProgressBarProps {
  movie: Movie;
  width: number;
  detailedProgressBar: boolean;
  bottomRadius?: boolean;
  isStandAlone?: boolean;
}

function MovieIndexProgressBar({
  movie,
  width,
  detailedProgressBar,
  bottomRadius,
  isStandAlone,
}: MovieIndexProgressBarProps) {
  const {
    id: movieId,
    movieFile,
    monitored,
    status,
    hasFile,
    isAvailable,
  } = movie;
  const queueDetails: MovieQueueDetails = useSelector(
    createMovieQueueItemsDetailsSelector(movieId)
  );

  const downloading = queueDetails.count > 0;
  let progress = 100;
  let kind: React.ComponentProps<typeof ProgressBar>['kind'] =
    getProgressBarKind(status, monitored, hasFile, isAvailable, downloading);
  let movieStatus = translate('NotAvailable');
  let title: string | undefined = undefined;

  if (movie.requiresVersionSelection) {
    const { total, available, cutoff, missing } = getVersionProgress(movie);
    progress = total ? (100 * available) / total : 0;
    movieStatus = total
      ? translate('VersionCompactProgress', { available, total })
      : translate('Paused');
    title = getVersionSummary(movie);
    if (downloading) {
      title += ` · ${translate('Downloading')}`;
    } else if (!monitored || !total) {
      kind = kinds.DEFAULT;
    } else if (cutoff) {
      kind = kinds.WARNING;
    } else if (missing) {
      kind = kinds.DANGER;
    } else {
      kind = available === total ? kinds.SUCCESS : kinds.PRIMARY;
    }
  } else if (downloading) {
    movieStatus = translate('Downloading');
  } else if (hasFile) {
    movieStatus = movieFile?.quality?.quality.name ?? translate('Downloaded');
  } else if (status === 'deleted') {
    movieStatus = translate('Deleted');
  } else if (isAvailable && !hasFile) {
    movieStatus = translate('Missing');
  }

  const attachedClassName = bottomRadius
    ? styles.progressRadius
    : styles.progress;
  const containerClassName = isStandAlone ? undefined : attachedClassName;

  return (
    <ProgressBar
      className={styles.progressBar}
      containerClassName={containerClassName}
      progress={progress}
      kind={kind}
      title={title}
      size={detailedProgressBar ? sizes.MEDIUM : sizes.SMALL}
      showText={detailedProgressBar}
      width={width}
      text={movieStatus}
    />
  );
}

export default MovieIndexProgressBar;
