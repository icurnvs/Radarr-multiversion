import React, { ChangeEvent, useCallback, useState } from 'react';
import { useSelector } from 'react-redux';
import AppState from 'App/State/AppState';
import Alert from 'Components/Alert';
import SelectInput from 'Components/Form/SelectInput';
import TextInput from 'Components/Form/TextInput';
import Button from 'Components/Link/Button';
import SpinnerButton from 'Components/Link/SpinnerButton';
import Modal from 'Components/Modal/Modal';
import ModalBody from 'Components/Modal/ModalBody';
import ModalContent from 'Components/Modal/ModalContent';
import ModalFooter from 'Components/Modal/ModalFooter';
import ModalHeader from 'Components/Modal/ModalHeader';
import { kinds, sizes } from 'Helpers/Props';
import Movie, { MovieVersion } from 'Movie/Movie';
import { MovieVersionSet } from 'Movie/VersionSets/useVersionSets';
import translate from 'Utilities/String/translate';
import styles from './MovieVersions.css';

type Props = {
  busy: boolean;
  error: string;
  onClose(): void;
  onSave(rows: MovieVersion[], name: string): void;
} & (
  | { movie: Movie; version: MovieVersion | null; versionSet?: never }
  | { movie?: never; version?: never; versionSet: MovieVersionSet }
);

function normalized(value?: string | null) {
  return value?.trim().toLowerCase() || null;
}

function criteria(version: MovieVersion) {
  return [
    normalized(version.cut),
    normalized(version.presentation),
    version.resolution ?? null,
    version.remastered ?? null,
  ];
}

export function describeVersion(version: MovieVersion) {
  return [
    version.cut?.trim() || translate('VersionAnyCut'),
    version.presentation?.trim(),
    version.remastered != null &&
      translate(
        version.remastered ? 'VersionRemastered' : 'VersionOriginalMaster'
      ),
    version.resolution
      ? `${version.resolution}p`
      : translate('VersionAnyResolution'),
  ]
    .filter(Boolean)
    .join(' · ');
}

function VersionEditor({
  movie,
  version,
  versionSet,
  busy,
  error,
  onClose,
  onSave,
}: Props) {
  const profiles = useSelector(
    (state: AppState) => state.settings.qualityProfiles.items
  );
  const newVersion: MovieVersion = {
    id: 0,
    movieId: movie?.id ?? 0,
    qualityProfileId: movie?.qualityProfileId ?? profiles[0]?.id ?? 0,
    label: '',
    revision: 0,
    monitored: true,
    isDefault: !!versionSet,
  };
  const [name, setName] = useState(versionSet?.name ?? '');
  const [rows, setRows] = useState<MovieVersion[]>(
    versionSet?.versions.length ? versionSet.versions : [version ?? newVersion]
  );
  const changeName = useCallback(
    ({ value }: { value: string }) => setName(value),
    []
  );
  const issues = rows.map((row, index) => {
    const own = criteria(row);
    const others = [
      ...(movie?.versions ?? []).filter((v) => v.id !== row.id),
      ...rows.filter((_, i) => i !== index),
    ];
    const duplicate = others.some(
      (v) =>
        criteria(v).every((c, i) => c === own[i]) ||
        (!!normalized(row.label) &&
          normalized(v.label) === normalized(row.label))
    );
    const overlap = others.find((v) =>
      criteria(v).every((c, i) => c == null || own[i] == null || c === own[i])
    );
    return { duplicate, overlap };
  });

  const update = useCallback(
    ({ name, value }: { name: string; value: string | boolean }) => {
      const [position, field] = name.split('.');
      let fieldValue: string | boolean | number | null = value;
      if (field === 'qualityProfileId' || field === 'resolution') {
        fieldValue = Number(value) || null;
      } else if (field === 'remastered') {
        fieldValue = value === '' ? null : value === 'true';
      } else if (field === 'cut' || field === 'presentation') {
        fieldValue = value || null;
      }
      setRows((current) =>
        current.map((row, i) =>
          i === Number(position) ? { ...row, [field]: fieldValue } : row
        )
      );
    },
    []
  );
  const toggle = useCallback(
    (e: ChangeEvent<HTMLInputElement>) => {
      update({ name: e.target.name, value: e.target.checked });
    },
    [update]
  );
  const remove = useCallback((e: React.SyntheticEvent) => {
    const index = Number(e.currentTarget.getAttribute('data-index'));
    setRows((current) => {
      const remaining = current.filter((_, i) => i !== index);
      if (current[index].isDefault && remaining.length) {
        remaining[0] = { ...remaining[0], isDefault: true };
      }
      return remaining;
    });
  }, []);
  const makeDefault = useCallback((e: ChangeEvent<HTMLInputElement>) => {
    const index = Number(e.target.value);
    setRows((current) =>
      current.map((row, i) => ({ ...row, isDefault: i === index }))
    );
  }, []);
  const addRow = useCallback(() => {
    setRows((current) => [
      ...current,
      { ...current[current.length - 1], isDefault: false, label: '' },
    ]);
  }, []);
  const save = useCallback(
    () => onSave(rows, name.trim()),
    [onSave, rows, name]
  );

  return (
    <Modal isOpen={true} size={sizes.LARGE} onModalClose={onClose}>
      <ModalContent onModalClose={onClose}>
        <ModalHeader>
          {versionSet ? (
            translate(versionSet.id ? 'VersionSetEdit' : 'VersionSetAdd')
          ) : (
            <>
              {translate(version ? 'VersionEdit' : 'VersionAdd')} —{' '}
              {movie.title}
            </>
          )}
        </ModalHeader>
        <ModalBody>
          {error ? <Alert kind={kinds.DANGER}>{error}</Alert> : null}
          {versionSet ? (
            <div className={styles.fields}>
              <label>
                {translate('Name')}
                <TextInput
                  name="name"
                  value={name}
                  autoFocus={true}
                  onChange={changeName}
                />
              </label>
            </div>
          ) : null}
          {version?.movieFileId ? (
            <p>
              {translate('VersionEditHelp', {
                file: version.relativePath ?? '',
              })}
            </p>
          ) : null}
          {rows.map((row, index) => (
            <div key={index} className={styles.editor}>
              <div className={styles.fields}>
                <label>
                  {translate('Label')}
                  <TextInput
                    name={`${index}.label`}
                    value={row.label}
                    autoFocus={!versionSet && index === 0}
                    placeholder={translate('VersionLabelHint')}
                    onChange={update}
                  />
                </label>
                <label>
                  {translate('QualityProfile')}
                  <SelectInput<string>
                    name={`${index}.qualityProfileId`}
                    value={row.qualityProfileId}
                    values={profiles.map((p) => ({ key: p.id, value: p.name }))}
                    onChange={update}
                  />
                </label>
                <label>
                  {translate('VersionCut')}
                  <TextInput
                    name={`${index}.cut`}
                    value={row.cut ?? ''}
                    placeholder={translate('VersionAnyCut')}
                    onChange={update}
                  />
                </label>
                <label>
                  {translate('VersionResolution')}
                  <SelectInput<string>
                    name={`${index}.resolution`}
                    value={row.resolution ?? ''}
                    values={[
                      { key: '', value: translate('VersionAnyResolution') },
                      ...[480, 576, 720, 1080, 2160, 4320].map((r) => ({
                        key: r,
                        value: r === 2160 ? '2160p (4K)' : `${r}p`,
                      })),
                    ]}
                    onChange={update}
                  />
                </label>
                <label>
                  {translate('VersionPresentation')}
                  <TextInput
                    name={`${index}.presentation`}
                    value={row.presentation ?? ''}
                    placeholder={translate('VersionPresentationHint')}
                    onChange={update}
                  />
                </label>
                <label>
                  {translate('VersionMaster')}
                  <SelectInput<string>
                    name={`${index}.remastered`}
                    value={row.remastered == null ? '' : String(row.remastered)}
                    values={[
                      { key: '', value: translate('VersionAnyMaster') },
                      { key: 'true', value: translate('VersionRemastered') },
                      {
                        key: 'false',
                        value: translate('VersionOriginalMaster'),
                      },
                    ]}
                    onChange={update}
                  />
                </label>
              </div>
              <div className={styles.actions}>
                <label>
                  <input
                    type="checkbox"
                    name={`${index}.monitored`}
                    checked={row.monitored}
                    onChange={toggle}
                  />{' '}
                  {translate('Monitored')}
                </label>
                {versionSet ? (
                  <label>
                    <input
                      type="radio"
                      name="defaultVersion"
                      value={index}
                      checked={row.isDefault}
                      onChange={makeDefault}
                    />{' '}
                    {translate('VersionMakeDefault')}
                  </label>
                ) : null}
                {version ? (
                  <label>
                    <input
                      type="checkbox"
                      disabled={version.isDefault}
                      name={`${index}.isDefault`}
                      checked={row.isDefault}
                      onChange={toggle}
                    />{' '}
                    {translate('VersionMakeDefault')}
                  </label>
                ) : null}
                {rows.length > 1 ? (
                  <Button
                    size={sizes.SMALL}
                    data-index={index}
                    onPress={remove}
                  >
                    {translate('Remove')}
                  </Button>
                ) : null}
              </div>
              {issues[index].duplicate ? (
                <Alert kind={kinds.DANGER}>
                  {translate('VersionDuplicate')}
                </Alert>
              ) : null}
              {!issues[index].duplicate && issues[index].overlap ? (
                <Alert kind={kinds.WARNING}>
                  {translate('VersionOverlap', {
                    label: issues[index].overlap?.label || translate('Version'),
                  })}
                </Alert>
              ) : null}
            </div>
          ))}
          {version ? null : (
            <Button onPress={addRow}>
              {translate('VersionAddCombination')}
            </Button>
          )}
          <h4>{translate('VersionPreview')}</h4>
          {rows.map((row, index) => (
            <div key={index}>
              {row.label || translate('Version')} — {describeVersion(row)} ·{' '}
              {profiles.find((p) => p.id === row.qualityProfileId)?.name}
            </div>
          ))}
        </ModalBody>
        <ModalFooter>
          <Button isDisabled={busy} onPress={onClose}>
            {translate('Cancel')}
          </Button>
          <SpinnerButton
            kind={kinds.PRIMARY}
            isSpinning={busy}
            isDisabled={
              busy ||
              issues.some((i) => i.duplicate) ||
              (versionSet != null && !name.trim()) ||
              rows.some((r) => !r.label.trim() || !r.qualityProfileId)
            }
            onPress={save}
          >
            {translate('Save')}
          </SpinnerButton>
        </ModalFooter>
      </ModalContent>
    </Modal>
  );
}

export default VersionEditor;
