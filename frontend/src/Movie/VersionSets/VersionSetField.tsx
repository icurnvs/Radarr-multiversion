import React, { useCallback } from 'react';
import { useSelector } from 'react-redux';
import AppState from 'App/State/AppState';
import FormGroup from 'Components/Form/FormGroup';
import FormInputGroup from 'Components/Form/FormInputGroup';
import FormLabel from 'Components/Form/FormLabel';
import { inputTypes } from 'Helpers/Props';
import { describeVersion } from 'Movie/Versions/VersionEditor';
import { InputChanged } from 'typings/inputs';
import { Failure } from 'typings/pending';
import translate from 'Utilities/String/translate';
import useVersionSets, { MovieVersionSet } from './useVersionSets';

export interface VersionSetSelection extends InputChanged<number | null> {
  selection?: MovieVersionSet;
}

interface Props {
  value?: number | null;
  errors?: Failure[];
  pending?: boolean;
  disabled?: boolean;
  bulk?: boolean;
  showEmpty?: boolean;
  onChange(change: VersionSetSelection): void;
}

function VersionSetField({
  value,
  pending,
  errors,
  disabled,
  bulk,
  showEmpty,
  onChange,
}: Props) {
  const { sets, loading, error } = useVersionSets();
  const profiles = useSelector(
    (state: AppState) => state.settings.qualityProfiles.items
  );
  const selected = sets.find((s) => s.id === value);
  const options = [
    {
      key: 0,
      value: translate(bulk ? 'VersionSetChoose' : 'VersionSetSingle'),
    },
    ...sets.map((s) => ({ key: s.id, value: s.name })),
  ];

  if (value && !selected) {
    options.push({
      key: value,
      value: translate(loading ? 'Loading' : 'VersionSetUnavailable'),
    });
  }

  const handleChange = useCallback(
    ({ name, value }: InputChanged<number>) => {
      onChange({
        name,
        value: value || null,
        selection: sets.find((s) => s.id === value),
      });
    },
    [sets, onChange]
  );

  if (!bulk && !showEmpty && !value && !sets.length && !error) {
    return null;
  }

  let helpText = '';
  if (!loading && !error && !sets.length) {
    helpText = translate('VersionSetSetup');
  } else if (selected && !bulk) {
    helpText = translate('VersionSetOverride');
  }

  const descriptions = selected?.versions.map((v) =>
    [
      v.label,
      describeVersion(v),
      profiles.find((p) => p.id === v.qualityProfileId)?.name,
      !bulk && v.isDefault && translate('Default'),
      !v.monitored && translate('Unmonitored'),
    ]
      .filter(Boolean)
      .join(' · ')
  );

  return (
    <FormGroup>
      <FormLabel>{translate('VersionSet')}</FormLabel>
      <FormInputGroup<number, 'select'>
        type={inputTypes.SELECT}
        name="movieVersionSetId"
        isDisabled={loading || disabled}
        value={value ?? 0}
        values={options}
        pending={pending}
        errors={errors}
        helpTextWarning={
          error ||
          (!loading && value && !selected
            ? translate('VersionSetUnavailable')
            : undefined)
        }
        helpText={helpText}
        helpTexts={descriptions}
        onChange={handleChange}
      />
    </FormGroup>
  );
}

export default VersionSetField;
