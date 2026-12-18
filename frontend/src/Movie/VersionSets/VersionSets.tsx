import React, { SyntheticEvent, useCallback, useState } from 'react';
import Alert from 'Components/Alert';
import FieldSet from 'Components/FieldSet';
import Button from 'Components/Link/Button';
import LoadingIndicator from 'Components/Loading/LoadingIndicator';
import ConfirmModal from 'Components/Modal/ConfirmModal';
import { kinds, sizes } from 'Helpers/Props';
import styles from 'Movie/Versions/MovieVersions.css';
import VersionEditor, { describeVersion } from 'Movie/Versions/VersionEditor';
import QualityProfileName from 'Settings/Profiles/Quality/QualityProfileName';
import translate from 'Utilities/String/translate';
import { MovieVersion } from '../Movie';
import useVersionSets, {
  MovieVersionSet,
  versionSetRequest,
} from './useVersionSets';

function VersionSets() {
  const { sets, loading, error, reload } = useVersionSets();
  const [editing, setEditing] = useState<MovieVersionSet>();
  const [removing, setRemoving] = useState<MovieVersionSet>();
  const [busy, setBusy] = useState(false);
  const [saveError, setSaveError] = useState('');

  const open = useCallback(
    (event: SyntheticEvent) => {
      const action = event.currentTarget.getAttribute('data-action');
      const id = Number(event.currentTarget.getAttribute('data-id'));
      const selected = sets.find((s) => s.id === id);
      setSaveError('');
      if (action === 'delete') {
        setRemoving(selected);
      } else {
        setEditing(selected ?? { id: 0, name: '', revision: 0, versions: [] });
      }
    },
    [sets]
  );

  const close = useCallback(() => {
    if (!busy) {
      setEditing(undefined);
      setRemoving(undefined);
      setSaveError('');
    }
  }, [busy]);

  const update = useCallback(
    async (method: string, path: string, payload?: MovieVersionSet) => {
      if (busy) {
        return;
      }
      setBusy(true);
      setSaveError('');
      try {
        await versionSetRequest(method, path, payload);
        setEditing(undefined);
        reload();
      } catch (e) {
        setSaveError(
          e instanceof Error ? e.message : translate('VersionSetRequestFailed')
        );
      } finally {
        setBusy(false);
        setRemoving(undefined);
      }
    },
    [busy, reload]
  );

  const save = useCallback(
    (versions: MovieVersion[], name: string) => {
      if (editing) {
        update(
          editing.id ? 'PUT' : 'POST',
          editing.id ? `/${editing.id}` : '',
          {
            ...editing,
            name,
            versions,
          }
        );
      }
    },
    [editing, update]
  );

  const remove = useCallback(() => {
    if (removing) {
      update('DELETE', `/${removing.id}?revision=${removing.revision}`);
    }
  }, [removing, update]);

  return (
    <FieldSet legend={translate('VersionSets')}>
      <div className={styles.toolbar}>
        <div className={styles.details}>{translate('VersionSetHelp')}</div>
        <Button isDisabled={busy || loading} onPress={open}>
          {translate('VersionSetAdd')}
        </Button>
      </div>
      {loading && !sets.length ? <LoadingIndicator /> : null}
      {error || (!editing && saveError) ? (
        <Alert kind={kinds.DANGER}>{error || saveError}</Alert>
      ) : null}
      {sets.map((set) => (
        <div key={set.id} className={styles.row}>
          <div className={styles.details}>
            <strong>{set.name}</strong>
            {set.versions.map((v) => (
              <div key={v.label}>
                {v.label} — {describeVersion(v)} ·{' '}
                <QualityProfileName qualityProfileId={v.qualityProfileId} />
                {v.isDefault ? ` · ${translate('Default')}` : null}
                {v.monitored ? null : ` · ${translate('Unmonitored')}`}
              </div>
            ))}
          </div>
          <div className={styles.actions}>
            <Button size={sizes.SMALL} data-id={set.id} onPress={open}>
              {translate('Edit')}
            </Button>
            <Button
              size={sizes.SMALL}
              data-id={set.id}
              data-action="delete"
              onPress={open}
            >
              {translate('Delete')}
            </Button>
          </div>
        </div>
      ))}
      {editing ? (
        <VersionEditor
          versionSet={editing}
          busy={busy}
          error={saveError}
          onClose={close}
          onSave={save}
        />
      ) : null}
      <ConfirmModal
        isOpen={!!removing}
        title={translate('VersionSetDelete')}
        message={translate('VersionSetDeleteMessage', {
          name: removing?.name ?? '',
        })}
        kind={kinds.DANGER}
        isSpinning={busy}
        confirmLabel={translate('Delete')}
        cancelLabel={translate('Cancel')}
        onConfirm={remove}
        onCancel={close}
      />
    </FieldSet>
  );
}

export default VersionSets;
