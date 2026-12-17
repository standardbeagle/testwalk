import { afterEach, beforeEach, describe, expect, it, vi } from 'vitest';
import { act, renderHook } from '@testing-library/react';
import { PathProvider, useNavigation } from '@standardbeagle/virtual-router';
import type { ReactNode } from 'react';
import { SAVE_DELAY_MS, useNoteEditor, type NotesApi } from './use-note-editor';

function server(): NotesApi & { notes: Record<string, string>; saves: Array<[string, string]> } {
  const notes: Record<string, string> = { a: 'groceries', b: 'standup notes' };
  const saves: Array<[string, string]> = [];
  return {
    notes,
    saves,
    load: async (id) => notes[id],
    save: async (id, text) => {
      saves.push([id, text]);
      notes[id] = text;
    },
  };
}

function editorAt(path: string, api: NotesApi) {
  const wrapper = ({ children }: { children: ReactNode }) => <PathProvider path={path}>{children}</PathProvider>;
  return renderHook(() => ({ editor: useNoteEditor(api), nav: useNavigation() }), { wrapper });
}

const settle = () => act(async () => {});

beforeEach(() => vi.useFakeTimers());
afterEach(() => vi.useRealTimers());

describe('useNoteEditor', () => {
  it('loads the note the path names', async () => {
    const api = server();
    const { result } = editorAt('/notes/a', api);
    await settle();
    expect(result.current.editor).toMatchObject({ id: 'a', draft: 'groceries', status: 'saved' });
  });

  it('saves a second after the last keystroke, once', async () => {
    const api = server();
    const { result } = editorAt('/notes/a', api);
    await settle();
    act(() => result.current.editor.edit('groceries, milk'));
    act(() => vi.advanceTimersByTime(500));
    act(() => result.current.editor.edit('groceries, milk, eggs'));
    expect(result.current.editor.status).toBe('unsaved');
    await act(async () => vi.advanceTimersByTime(SAVE_DELAY_MS));
    expect(api.saves).toEqual([['a', 'groceries, milk, eggs']]);
    expect(result.current.editor.status).toBe('saved');
  });

  it('opens another note with its own text', async () => {
    const api = server();
    const { result } = editorAt('/notes/a', api);
    await settle();
    act(() => result.current.nav.navigate('/notes/b'));
    await settle();
    expect(result.current.editor).toMatchObject({ id: 'b', draft: 'standup notes', status: 'saved' });
  });

  it('saves edits made after opening another note to that note', async () => {
    const api = server();
    const { result } = editorAt('/notes/a', api);
    await settle();
    act(() => result.current.nav.navigate('/notes/b'));
    await settle();
    act(() => result.current.editor.edit('standup notes, blockers'));
    await act(async () => vi.advanceTimersByTime(SAVE_DELAY_MS));
    expect(api.notes).toEqual({ a: 'groceries', b: 'standup notes, blockers' });
  });
});
