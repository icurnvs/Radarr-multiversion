import React, { useCallback, useMemo, useState } from 'react';
import { useDispatch, useSelector } from 'react-redux';
import AppState from 'App/State/AppState';
import Alert from 'Components/Alert';
import Button from 'Components/Link/Button';
import SpinnerButton from 'Components/Link/SpinnerButton';
import Modal from 'Components/Modal/Modal';
import ModalBody from 'Components/Modal/ModalBody';
import ModalContent from 'Components/Modal/ModalContent';
import ModalFooter from 'Components/Modal/ModalFooter';
import ModalHeader from 'Components/Modal/ModalHeader';
import { kinds } from 'Helpers/Props';
import styles from 'Movie/Versions/MovieVersions.css';
import { fetchMovies } from 'Store/Actions/movieActions';
import translate from 'Utilities/String/translate';
import {
  MovieVersionSet,
  VersionSetChange,
  versionSetRequest,
} from './useVersionSets';
import VersionSetField, { VersionSetSelection } from './VersionSetField';

interface Props {
  movieIds: number[];
  onClose(): void;
}

function ApplyVersionSetModal({ movieIds, onClose }: Props) {
  const dispatch = useDispatch();
  const movies = useSelector((state: AppState) => state.movies.items);
  const titles = useMemo(
    () => new Map(movies.map((m) => [m.id, `${m.title} (${m.year})`])),
    [movies]
  );
  const [selected, setSelected] = useState<MovieVersionSet>();
  const [changes, setChanges] = useState<VersionSetChange[]>();
  const [busy, setBusy] = useState(false);
  const [applied, setApplied] = useState(false);
  const [error, setError] = useState('');

  const close = useCallback(() => {
    if (!busy) {
      onClose();
    }
  }, [busy, onClose]);

  const handleChange = useCallback(({ selection }: VersionSetSelection) => {
    setSelected(selection);
    setChanges(undefined);
    setError('');
  }, []);

  const submit = useCallback(async () => {
    if (!selected || busy || applied) {
      return;
    }

    setBusy(true);
    setError('');
    try {
      const action = changes ? 'apply' : 'preview';
      const result = await versionSetRequest<VersionSetChange[]>(
        'POST',
        `/${selected.id}/${action}`,
        { movieIds, revision: selected.revision }
      );
      setChanges(result);
      if (changes) {
        setApplied(true);
        dispatch(fetchMovies());
      }
    } catch (e) {
      if (changes) {
        // An earlier movie may already have been committed. Refresh before previewing again.
        dispatch(fetchMovies());
      }
      setSelected(undefined);
      setError(
        e instanceof Error ? e.message : translate('VersionSetRequestFailed')
      );
      setChanges(undefined);
    } finally {
      setBusy(false);
    }
  }, [selected, busy, applied, changes, movieIds, dispatch]);

  const count = changes?.reduce((total, c) => total + c.added.length, 0);

  return (
    <Modal isOpen={true} onModalClose={close}>
      <ModalContent onModalClose={close}>
        <ModalHeader>{translate('VersionSetApply')}</ModalHeader>
        <ModalBody>
          <p>{translate('VersionSetBulkHelp', { count: movieIds.length })}</p>
          <VersionSetField
            key={error}
            value={selected?.id}
            bulk={true}
            disabled={busy || applied}
            onChange={handleChange}
          />
          {error ? <Alert kind={kinds.DANGER}>{error}</Alert> : null}
          {changes ? (
            <>
              <h4>
                {translate(
                  applied ? 'VersionSetApplied' : 'VersionSetPreview',
                  { count: count ?? 0 }
                )}
              </h4>
              {changes.map((row) => (
                <div key={row.movieId} className={styles.row}>
                  <div className={styles.details}>
                    <strong>{titles.get(row.movieId) ?? row.movieId}</strong>
                    {row.added.length ? (
                      <div>
                        {translate(
                          applied ? 'VersionSetAdded' : 'VersionSetAdditions',
                          { labels: row.added.map((v) => v.label).join(', ') }
                        )}
                      </div>
                    ) : null}
                    {row.skipped.length ? (
                      <div>
                        {translate('VersionSetSkipped', {
                          labels: row.skipped.map((v) => v.label).join(', '),
                        })}
                      </div>
                    ) : null}
                  </div>
                </div>
              ))}
            </>
          ) : null}
        </ModalBody>
        <ModalFooter>
          <Button isDisabled={busy} onPress={close}>
            {translate(applied ? 'Close' : 'Cancel')}
          </Button>
          {applied ? null : (
            <SpinnerButton
              kind={kinds.PRIMARY}
              isDisabled={!selected || busy || count === 0}
              isSpinning={busy}
              onPress={submit}
            >
              {translate(changes ? 'Apply' : 'VersionPreview')}
            </SpinnerButton>
          )}
        </ModalFooter>
      </ModalContent>
    </Modal>
  );
}

export default ApplyVersionSetModal;
