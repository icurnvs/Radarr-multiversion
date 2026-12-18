import React, { SyntheticEvent, useCallback, useState } from 'react';
import { useDispatch, useSelector } from 'react-redux';
import AppState from 'App/State/AppState';
import * as commandNames from 'Commands/commandNames';
import Alert from 'Components/Alert';
import FieldSet from 'Components/FieldSet';
import SelectInput from 'Components/Form/SelectInput';
import Label from 'Components/Label';
import Button from 'Components/Link/Button';
import SpinnerButton from 'Components/Link/SpinnerButton';
import ConfirmModal from 'Components/Modal/ConfirmModal';
import { kinds, sizes } from 'Helpers/Props';
import Movie, { MovieVersion } from 'Movie/Movie';
import QualityProfileName from 'Settings/Profiles/Quality/QualityProfileName';
import { executeCommand } from 'Store/Actions/commandActions';
import { fetchMovies } from 'Store/Actions/movieActions';
import { fetchMovieFiles } from 'Store/Actions/movieFileActions';
import createCommandsSelector from 'Store/Selectors/createCommandsSelector';
import { findCommand, isCommandExecuting } from 'Utilities/Command';
import translate from 'Utilities/String/translate';
import VersionEditor, { describeVersion } from './VersionEditor';
import styles from './MovieVersions.css';

interface Action {
  title: string;
  message: string;
  method: 'PUT' | 'DELETE';
  path: string;
  body?: object;
}

async function writeVersion(method: string, path: string, body?: object) {
  const response = await fetch(`${window.Radarr.apiRoot}/movieversion${path}`, {
    method,
    headers: {
      'X-Api-Key': window.Radarr.apiKey,
      'Content-Type': 'application/json',
    },
    body: body ? JSON.stringify(body) : undefined,
  });

  if (!response.ok) {
    const error = await response.json().catch(() => null);
    throw new Error(error?.message ?? translate('VersionSaveFailed'));
  }
}

interface MovieVersionsProps {
  movie: Movie;
  onInteractiveSearch(version: MovieVersion): void;
}

function MovieVersions({ movie, onInteractiveSearch }: MovieVersionsProps) {
  const commands = useSelector(createCommandsSelector());
  const dispatch = useDispatch();
  const files = useSelector((state: AppState) => state.movieFiles.items);
  const [editing, setEditing] = useState<MovieVersion | null | undefined>();
  const [confirm, setConfirm] = useState<Action | null>(null);
  const [busy, setBusy] = useState(false);
  const [error, setError] = useState('');
  const versions = movie.versions ?? [];
  const available = versions.filter(
    (v) => v.movieFileId && !v.needsReview
  ).length;
  const unassigned = files.filter(
    (file) =>
      file.movieId === movie.id &&
      !versions.some((v) => v.movieFileId === file.id)
  );

  const refresh = useCallback(() => {
    dispatch(fetchMovies({ id: movie.id }));
    dispatch(fetchMovieFiles({ movieId: movie.id }));
  }, [dispatch, movie.id]);

  const run = useCallback(
    async (action: () => Promise<void>) => {
      if (busy) {
        return;
      }
      setBusy(true);
      setError('');
      try {
        await action();
        setEditing(undefined);
      } catch (e) {
        setError(
          e instanceof Error ? e.message : translate('VersionSaveFailed')
        );
      } finally {
        setBusy(false);
        setConfirm(null);
        refresh();
      }
    },
    [busy, refresh]
  );

  const assign = useCallback(
    (version: MovieVersion, movieFileId: number) => {
      const source = movie.versions?.find((v) => v.movieFileId === movieFileId);
      const file = files.find((f) => f.id === movieFileId);
      if (!file) {
        return;
      }
      setConfirm({
        title: translate(
          source?.id === version.id ? 'VersionConfirmFile' : 'VersionAssignFile'
        ),
        message: translate('VersionAssignmentMessage', {
          file: file.relativePath,
          source: source?.label ?? translate('VersionUnassigned'),
          destination: version.label,
        }),
        path: `/${version.id}/file`,
        method: 'PUT',
        body: {
          movieFileId,
          revision: version.revision,
          sourceVersionId: source?.id,
        },
      });
    },
    [files, movie.versions]
  );

  const add = useCallback(() => {
    setError('');
    setEditing(null);
  }, []);
  const close = useCallback(() => {
    if (!busy) {
      setEditing(undefined);
      setError('');
    }
  }, [busy]);
  const save = useCallback(
    (rows: MovieVersion[]) =>
      run(async () => {
        for (const row of rows) {
          await writeVersion(
            row.id ? 'PUT' : 'POST',
            row.id ? `/${row.id}` : '',
            row
          );
        }
      }),
    [run]
  );
  const cancel = useCallback(() => setConfirm(null), []);
  const apply = useCallback(() => {
    if (confirm) {
      run(() => writeVersion(confirm.method, confirm.path, confirm.body));
    }
  }, [confirm, run]);
  const chooseFile = useCallback(
    ({ name, value }: { name: string; value: string }) => {
      const version = movie.versions?.find((v) => v.id === Number(name));
      if (version) {
        assign(version, Number(value));
      }
    },
    [movie.versions, assign]
  );
  const onAction = useCallback(
    (event: SyntheticEvent) => {
      const id = Number(event.currentTarget.getAttribute('data-version'));
      const v = movie.versions?.find((version) => version.id === id);
      if (!v) {
        return;
      }
      switch (event.currentTarget.getAttribute('data-action')) {
        case 'search':
          dispatch(
            executeCommand({
              name: commandNames.MOVIE_SEARCH,
              movieIds: [movie.id],
              movieVersionId: v.id,
              movieVersionRevision: v.revision,
            })
          );
          break;
        case 'interactive':
          onInteractiveSearch(v);
          break;
        case 'edit':
          setError('');
          setEditing(v);
          break;
        case 'review':
          if (v.movieFileId) {
            assign(v, v.movieFileId);
          }
          break;
        case 'unassign':
          setConfirm({
            title: translate('VersionUnassign'),
            message: translate('VersionUnassignMessage', {
              file: v.relativePath ?? '',
              label: v.label,
            }),
            method: 'DELETE',
            path: `/${v.id}/file?movieFileId=${v.movieFileId}&revision=${v.revision}`,
          });
          break;
        case 'remove':
          setConfirm({
            title: translate('VersionRemove'),
            message: translate('VersionRemoveMessage', { label: v.label }),
            method: 'DELETE',
            path: `/${v.id}?revision=${v.revision}`,
          });
          break;
        default:
          break;
      }
    },
    [movie.id, movie.versions, assign, dispatch, onInteractiveSearch]
  );

  return (
    <FieldSet legend={translate('Versions')}>
      <div className={styles.toolbar}>
        <div>
          <strong>
            {translate('VersionProgress', {
              available,
              total: versions.length,
            })}
          </strong>
          {movie.requiresVersionSelection ? (
            <div>{translate('VersionSearchHelp')}</div>
          ) : null}
        </div>
        <Button kind={kinds.PRIMARY} isDisabled={busy} onPress={add}>
          {translate('VersionAdd')}
        </Button>
      </div>
      {error && editing === undefined ? (
        <Alert kind={kinds.DANGER}>{error}</Alert>
      ) : null}
      {versions.map((v) => {
        const searching = isCommandExecuting(
          findCommand(commands, {
            name: commandNames.MOVIE_SEARCH,
            movieIds: [movie.id],
            movieVersionId: v.id,
          })
        );
        const fileKind = v.movieFileId ? kinds.SUCCESS : kinds.DEFAULT;
        const fileState = v.movieFileId ? 'Downloaded' : 'Missing';
        return (
          <div key={v.id} className={styles.row}>
            <div className={styles.details}>
              <strong>{v.label}</strong>{' '}
              {v.isDefault ? <Label>{translate('Default')}</Label> : null}
              <div>
                {describeVersion(v)} ·{' '}
                <QualityProfileName qualityProfileId={v.qualityProfileId} />
              </div>
            </div>
            <div className={styles.details}>
              <Label kind={v.needsReview ? kinds.WARNING : fileKind}>
                {translate(v.needsReview ? 'VersionReview' : fileState)}
              </Label>{' '}
              <span>
                {translate(
                  v.monitored && movie.monitored ? 'Monitored' : 'Paused'
                )}
              </span>
              {v.movieFileId ? (
                <div>{v.relativePath}</div>
              ) : (
                <SelectInput<string>
                  name={String(v.id)}
                  value=""
                  values={[
                    {
                      key: '',
                      value: translate('VersionAssignFile'),
                      disabled: true,
                    },
                    ...files
                      .filter((f) => f.movieId === movie.id)
                      .map((f) => ({
                        key: f.id,
                        value: f.relativePath,
                      })),
                  ]}
                  isDisabled={
                    busy || !files.some((f) => f.movieId === movie.id)
                  }
                  onChange={chooseFile}
                />
              )}
            </div>
            <div className={styles.actions}>
              {movie.requiresVersionSelection && !v.needsReview ? (
                <>
                  <SpinnerButton
                    size={sizes.SMALL}
                    isSpinning={searching}
                    isDisabled={
                      busy || searching || !v.monitored || !movie.monitored
                    }
                    data-version={v.id}
                    data-action="search"
                    onPress={onAction}
                  >
                    {translate('AutomaticSearch')}
                  </SpinnerButton>
                  <Button
                    size={sizes.SMALL}
                    isDisabled={busy}
                    data-version={v.id}
                    data-action="interactive"
                    onPress={onAction}
                  >
                    {translate('InteractiveSearch')}
                  </Button>
                </>
              ) : null}
              {v.needsReview && v.movieFileId ? (
                <Button
                  size={sizes.SMALL}
                  kind={kinds.PRIMARY}
                  isDisabled={busy}
                  data-version={v.id}
                  data-action="review"
                  onPress={onAction}
                >
                  {translate('VersionConfirmFile')}
                </Button>
              ) : null}
              <Button
                size={sizes.SMALL}
                isDisabled={busy}
                data-version={v.id}
                data-action="edit"
                onPress={onAction}
              >
                {translate('Edit')}
              </Button>
              {v.movieFileId ? (
                <Button
                  size={sizes.SMALL}
                  isDisabled={busy}
                  data-version={v.id}
                  data-action="unassign"
                  onPress={onAction}
                >
                  {translate('VersionUnassign')}
                </Button>
              ) : null}
              {v.isDefault ? null : (
                <Button
                  size={sizes.SMALL}
                  isDisabled={busy}
                  data-version={v.id}
                  data-action="remove"
                  onPress={onAction}
                >
                  {translate('VersionRemove')}
                </Button>
              )}
            </div>
          </div>
        );
      })}
      {unassigned.length ? (
        <div className={styles.row}>
          <strong>{translate('VersionUnassigned')}</strong>
          <div className={styles.details}>
            {unassigned.map((f) => (
              <div key={f.id}>{f.relativePath}</div>
            ))}
          </div>
        </div>
      ) : null}
      {editing === undefined ? null : (
        <VersionEditor
          movie={movie}
          version={editing}
          error={error}
          busy={busy}
          onClose={close}
          onSave={save}
        />
      )}
      <ConfirmModal
        isOpen={!!confirm}
        title={confirm?.title ?? ''}
        message={confirm?.message}
        confirmLabel={confirm?.title}
        isSpinning={busy}
        onCancel={cancel}
        onConfirm={apply}
      />
    </FieldSet>
  );
}

export default MovieVersions;
