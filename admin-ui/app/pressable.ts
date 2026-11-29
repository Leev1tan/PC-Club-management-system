import type { KeyboardEvent } from 'react';

/**
 * Props for a clickable element that is not a <button> (a choice tile, a PC card): it can be reached
 * with Tab and pressed with Enter or Space. Keys of the inner buttons (a popover in a PC card) are not
 * taken. `pressed` marks the selected tile of a group for screen readers.
 */
export function pressable(onPress: () => void, pressed?: boolean) {
  return {
    role: 'button' as const,
    tabIndex: 0,
    'aria-pressed': pressed,
    onClick: onPress,
    onKeyDown: (e: KeyboardEvent<HTMLElement>) => {
      if (e.target !== e.currentTarget || (e.key !== 'Enter' && e.key !== ' ')) return;
      e.preventDefault();
      onPress();
    },
  };
}
