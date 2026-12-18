import React from 'react';
import Label from 'Components/Label';
import RelativeDateCell from 'Components/Table/Cells/RelativeDateCell';
import TableRowCell from 'Components/Table/Cells/TableRowCell';
import TableSelectCell from 'Components/Table/Cells/TableSelectCell';
import Column from 'Components/Table/Column';
import TableRow from 'Components/Table/TableRow';
import { kinds } from 'Helpers/Props';
import Movie from 'Movie/Movie';
import MovieSearchCell from 'Movie/MovieSearchCell';
import MovieStatus from 'Movie/MovieStatus';
import MovieTitleLink from 'Movie/MovieTitleLink';
import { getWantedVersions, WantedView } from 'Movie/Versions/versionStatus';
import MovieFileLanguages from 'MovieFile/MovieFileLanguages';
import { SelectStateInputProps } from 'typings/props';
import styles from './WantedMovieRow.css';

interface WantedMovieRowProps {
  movie: Movie;
  view: WantedView;
  isSelected?: boolean;
  columns: Column[];
  onSelectedChange: (options: SelectStateInputProps) => void;
}

function WantedMovieRow({
  movie,
  view,
  isSelected,
  columns,
  onSelectedChange,
}: WantedMovieRowProps) {
  const { id, title, titleSlug, year, monitored } = movie;
  const rows = movie.requiresVersionSelection
    ? getWantedVersions(movie, view)
    : [undefined];
  const visibleColumns = columns.filter((column) => column.isVisible);
  const showTitle = visibleColumns.some(
    (column) => column.name === 'movieMetadata.sortTitle'
  );

  return (
    <>
      {rows.map((version, index) => {
        const fileId = version
          ? version.movieFileId ?? undefined
          : movie.movieFileId;
        const versionName = version ? (
          <div className={styles.version}>
            <Label kind={version.wantedCutoff ? kinds.WARNING : kinds.INFO}>
              {version.label}
            </Label>
            {version.upgradeReason ? (
              <span>{version.upgradeReason}</span>
            ) : null}
          </div>
        ) : null;

        return (
          <TableRow key={version?.id ?? id}>
            {index === 0 ? (
              <TableSelectCell
                id={id}
                rowSpan={rows.length}
                isSelected={isSelected}
                onSelectedChange={onSelectedChange}
              />
            ) : null}

            {visibleColumns.map(({ name }) => {
              switch (name) {
                case 'movieMetadata.sortTitle':
                  return (
                    <TableRowCell key={name}>
                      <MovieTitleLink titleSlug={titleSlug} title={title} />
                      {versionName}
                    </TableRowCell>
                  );
                case 'movieMetadata.year':
                  return <TableRowCell key={name}>{year}</TableRowCell>;
                case 'movieMetadata.inCinemas':
                case 'movieMetadata.digitalRelease':
                case 'movieMetadata.physicalRelease': {
                  const field = name.split('.')[1] as
                    | 'inCinemas'
                    | 'digitalRelease'
                    | 'physicalRelease';
                  return (
                    <RelativeDateCell
                      key={name}
                      date={movie[field]}
                      timeForToday={false}
                    />
                  );
                }
                case 'movies.lastSearchTime':
                  return (
                    <RelativeDateCell
                      key={name}
                      date={
                        version ? version.lastSearchTime : movie.lastSearchTime
                      }
                      includeSeconds={true}
                    />
                  );
                case 'languages':
                  return (
                    <TableRowCell key={name} className={styles.languages}>
                      {fileId ? (
                        <MovieFileLanguages movieFileId={fileId} />
                      ) : null}
                    </TableRowCell>
                  );
                case 'status':
                  return (
                    <TableRowCell key={name} className={styles.status}>
                      <MovieStatus
                        movie={movie}
                        movieVersion={version}
                        movieFileId={fileId}
                      />
                    </TableRowCell>
                  );
                case 'actions':
                  return (
                    <MovieSearchCell
                      key={name}
                      movieId={id}
                      movieVersion={version}
                      monitored={monitored}
                    >
                      {showTitle ? null : versionName}
                    </MovieSearchCell>
                  );
                default:
                  return null;
              }
            })}
          </TableRow>
        );
      })}
    </>
  );
}

export default WantedMovieRow;
