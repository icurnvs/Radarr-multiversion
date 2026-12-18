import { useCallback } from 'react';
import { useDispatch, useSelector } from 'react-redux';
import AppState from 'App/State/AppState';
import { MOVIE_SEARCH } from 'Commands/commandNames';
import Movie from 'Movie/Movie';
import { getVersionSearch } from 'Movie/Versions/versionStatus';
import { executeCommand } from 'Store/Actions/commandActions';

export default function useMovieIndexSearch(movie: Movie) {
  const dispatch = useDispatch();
  const filter = useSelector(
    (state: AppState) => state.movieIndex.selectedFilterKey
  );
  return useCallback(() => {
    const targets = getVersionSearch([movie], [movie.id], filter);
    if (targets.movieIds.length) {
      dispatch(executeCommand({ name: MOVIE_SEARCH, ...targets }));
    }
  }, [dispatch, movie, filter]);
}
