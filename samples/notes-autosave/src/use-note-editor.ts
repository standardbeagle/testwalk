// The notes app's editor, on /notes/:id. Typing changes the draft at once; the draft is saved one second
// after the last keystroke, so a burst of typing is one save.
import { useEffect, useRef, useState } from 'react';
import { usePath } from '@standardbeagle/virtual-router';

export interface NotesApi {
  load(id: string): Promise<string>;
  save(id: string, text: string): Promise<void>;
}

export type SaveStatus = 'loading' | 'saved' | 'unsaved' | 'saving';

export const SAVE_DELAY_MS = 1000;

export function useNoteEditor(api: NotesApi) {
  const id = usePath().split('/')[2];
  const [draft, setDraft] = useState('');
  const [status, setStatus] = useState<SaveStatus>('loading');
  const timer = useRef<ReturnType<typeof setTimeout>>();
  // The open note's id, kept in a ref so the delayed save never reads an old one.
  const idRef = useRef(id);
  idRef.current = id;

  useEffect(() => {
    let live = true;
    setStatus('loading');
    api.load(id).then((text) => {
      if (!live) return;
      setDraft(text);
      setStatus('saved');
    });
    return () => {
      live = false;
    };
  }, [api, id]);

  useEffect(() => () => clearTimeout(timer.current), []);

  function edit(text: string) {
    setDraft(text);
    setStatus('unsaved');
    clearTimeout(timer.current);
    timer.current = setTimeout(() => {
      setStatus('saving');
      api.save(idRef.current, text).then(() => setStatus('saved'));
    }, SAVE_DELAY_MS);
  }

  return { id, draft, status, edit };
}
