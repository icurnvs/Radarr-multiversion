import React, { useCallback } from 'react';
import { useDispatch, useSelector } from 'react-redux';
import { MOVIE_SEARCH } from 'Commands/commandNames';
import IconButton from 'Components/Link/IconButton';
import SpinnerIconButton from 'Components/Link/SpinnerIconButton';
import TableRowCell from 'Components/Table/Cells/TableRowCell';
import useModalOpenState from 'Helpers/Hooks/useModalOpenState';
import { icons } from 'Helpers/Props';
import { MovieVersion } from 'Movie/Movie';
import { isVersionSearching } from 'Movie/Versions/versionStatus';
import { executeCommand } from 'Store/Actions/commandActions';
import createExecutingCommandsSelector from 'Store/Selectors/createExecutingCommandsSelector';
import translate from 'Utilities/String/translate';
import MovieInteractiveSearchModal from './Search/MovieInteractiveSearchModal';
import styles from './MovieSearchCell.css';

interface MovieSearchCellProps {
  movieId: number;
  movieVersion?: MovieVersion;
  monitored: boolean;
  children?: React.ReactNode;
}

function MovieSearchCell({
  movieId,
  movieVersion,
  monitored,
  children,
}: MovieSearchCellProps) {
  const executingCommands = useSelector(createExecutingCommandsSelector());
  const isSearching = isVersionSearching(
    executingCommands,
    movieId,
    movieVersion?.id
  );

  const dispatch = useDispatch();

  const [
    isInteractiveSearchModalOpen,
    setInteractiveSearchModalOpen,
    setInteractiveSearchModalClosed,
  ] = useModalOpenState(false);

  const handleSearchPress = useCallback(() => {
    dispatch(
      executeCommand({
        name: MOVIE_SEARCH,
        movieIds: [movieId],
        movieVersionId: movieVersion?.id,
        movieVersionRevision: movieVersion?.revision,
      })
    );
  }, [movieId, movieVersion, dispatch]);

  return (
    <TableRowCell className={styles.movieSearchCell}>
      {children}
      <SpinnerIconButton
        name={icons.SEARCH}
        isSpinning={isSearching}
        isDisabled={!monitored || isSearching}
        title={
          monitored
            ? translate('AutomaticSearch')
            : translate('MovieIsNotMonitored')
        }
        onPress={handleSearchPress}
      />

      <IconButton
        name={icons.INTERACTIVE}
        title={translate('InteractiveSearch')}
        onPress={setInteractiveSearchModalOpen}
      />

      <MovieInteractiveSearchModal
        isOpen={isInteractiveSearchModalOpen}
        movieId={movieId}
        movieVersion={movieVersion}
        onModalClose={setInteractiveSearchModalClosed}
      />
    </TableRowCell>
  );
}

export default MovieSearchCell;
