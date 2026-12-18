import { debounce } from 'lodash';
import { useEffect } from 'react';
import { useDispatch, useSelector } from 'react-redux';
import AppState from 'App/State/AppState';
import { fetchCutoffUnmet, fetchMissing } from 'Store/Actions/wantedActions';
import {
  registerPagePopulator,
  unregisterPagePopulator,
} from 'Utilities/pagePopulator';

export default function useWantedRefresh(section: 'missing' | 'cutoffUnmet') {
  const dispatch = useDispatch();
  const { page, totalPages, isPopulated, isFetching } = useSelector(
    (state: AppState) => state.wanted[section]
  );
  const fetchPage = section === 'missing' ? fetchMissing : fetchCutoffUnmet;

  useEffect(() => {
    const repopulate = debounce(
      () => {
        dispatch(fetchPage());
      },
      150,
      { maxWait: 1000 }
    );

    registerPagePopulator(repopulate, [
      'movieUpdated',
      'movieDeleted',
      'wantedUpdated',
      'movieFileUpdated',
      'movieFileDeleted',
    ]);

    return () => {
      unregisterPagePopulator(repopulate);
      repopulate.cancel();
    };
  }, [dispatch, fetchPage]);

  // Assigning, pausing or upgrading a version can remove the last movie on a page.
  useEffect(() => {
    if (isPopulated && !isFetching && page > totalPages && totalPages > 0) {
      dispatch(fetchPage({ page: totalPages }));
    }
  }, [dispatch, fetchPage, isFetching, isPopulated, page, totalPages]);
}
