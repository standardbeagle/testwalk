// The adapter between models/note-editor.kdl and the editor hook. The hook renders inside
// @standardbeagle/virtual-router at /notes/a, over an in-memory notes server; fake timers hold the autosave
// until the model's clock step lets a second pass.
import { vi } from 'vitest';
import { fileURLToPath } from 'node:url';
import { dirname, join } from 'node:path';
import * as router from '@standardbeagle/virtual-router';
import { defineHookDriver, hookModel, virtualRouter } from '../test/statewalk-react-hooks/src/index.ts';
import { useNoteEditor, type NotesApi } from '../src/use-note-editor';

vi.mock('react', async (importOriginal) =>
  (await import('../test/statewalk-react-hooks/src/react-instrument.ts')).instrumentReact(await importOriginal()));

type Editor = ReturnType<typeof useNoteEditor>;

hookModel(
  defineHookDriver<Record<string, never>, Editor, { api: NotesApi; notes: Record<string, string> }>({
    name: 'note-editor',
    hookMachine: 'Editor',
    // The server: two notes, read and written at once.
    setup: () => {
      const notes: Record<string, string> = { a: 'groceries', b: 'standup notes' };
      const api: NotesApi = { load: async (id) => notes[id], save: async (id, text) => void (notes[id] = text) };
      return { api, notes };
    },
    router: () => virtualRouter(router, { initial: '/notes/a' }),
    hook: (_props, { setup }) => useNoteEditor(setup.api),
    actions: {
      edit: ({ result }) => result!.edit('groceries, milk'),
      open_b: ({ kit }) => kit.router!.navigate('/notes/b'),
    },
    observe: {
      Editor: ({ phase, result, setup }) => ({
        state:
          phase !== 'Mounted' ? phase : result!.id === 'b' ? 'OnB' : result!.status === 'unsaved' ? 'OnADirty' : 'OnA',
        fields: { draft: result?.draft ?? '', aText: setup.notes.a, bText: setup.notes.b },
      }),
    },
  }),
  { model: join(dirname(fileURLToPath(import.meta.url)), 'note-editor.kdl') },
);
