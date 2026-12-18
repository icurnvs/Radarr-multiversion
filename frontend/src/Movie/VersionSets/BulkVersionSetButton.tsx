import React, { useCallback, useState } from 'react';
import Button from 'Components/Link/Button';
import Modal from 'Components/Modal/Modal';
import ModalBody from 'Components/Modal/ModalBody';
import ModalContent from 'Components/Modal/ModalContent';
import ModalFooter from 'Components/Modal/ModalFooter';
import ModalHeader from 'Components/Modal/ModalHeader';
import useModalOpenState from 'Helpers/Hooks/useModalOpenState';
import { kinds } from 'Helpers/Props';
import translate from 'Utilities/String/translate';
import { MovieVersionSet } from './useVersionSets';
import VersionSetField, { VersionSetSelection } from './VersionSetField';

interface Props {
  count: number;
  busy: boolean;
  value?: MovieVersionSet;
  onChange(set?: MovieVersionSet): void;
}

// New movies get all rows in the chosen set. Existing movies use the per-movie preview instead.
function BulkVersionSetButton({ count, busy, value, onChange }: Props) {
  const [isOpen, open, close] = useModalOpenState(false);
  const [selected, setSelected] = useState<MovieVersionSet>();
  const edit = useCallback(() => {
    setSelected(value);
    open();
  }, [open, value]);
  const change = useCallback(
    ({ selection }: VersionSetSelection) => setSelected(selection),
    []
  );
  const apply = useCallback(() => {
    onChange(selected);
    close();
  }, [selected, onChange, close]);

  return (
    <>
      <Button isDisabled={busy || !count} onPress={edit}>
        {value
          ? translate('VersionSetSelected', { name: value.name })
          : translate('VersionSet')}
      </Button>

      <Modal isOpen={isOpen} onModalClose={close}>
        <ModalContent onModalClose={close}>
          <ModalHeader>{translate('VersionSet')}</ModalHeader>
          <ModalBody>
            <p>{translate('MoviesSelectedInterp', { count })}</p>
            <VersionSetField
              value={selected?.id}
              showEmpty={true}
              onChange={change}
            />
          </ModalBody>
          <ModalFooter>
            <Button onPress={close}>{translate('Cancel')}</Button>
            <Button kind={kinds.PRIMARY} onPress={apply}>
              {translate('Apply')}
            </Button>
          </ModalFooter>
        </ModalContent>
      </Modal>
    </>
  );
}

export default BulkVersionSetButton;
