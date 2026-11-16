import CodeEditor from './CodeEditor';
import React from 'react';
import { fireEvent, render } from '@testing-library/react';

describe('CodeEditor search panel', () => {
  it('stays open across parent re-renders, supports Enter, and Escape only closes the panel', () => {
    vi.spyOn(console, 'log').mockImplementation(() => {});
    let view;
    const props = {
      onCreateEditor: (created) => {
        view = created;
      },
      value: 'foo: 1\nbar: foo\nbaz: foo\n',
    };
    const { container, rerender } = render(
      <CodeEditor {...props} onChange={() => {}} />,
    );

    fireEvent.keyDown(view.contentDOM, { ctrlKey: true, key: 'f' });
    const field = () => container.querySelector('.cm-search input[name="search"]');
    expect(field()).not.toBeNull();

    // A parent re-render passes a fresh inline onChange; this used to reconfigure
    // the editor and drop the panel before the user could type.
    rerender(<CodeEditor {...props} onChange={() => {}} />);
    expect(field()).not.toBeNull();

    fireEvent.change(field(), { target: { value: 'foo' } });
    fireEvent.keyDown(field(), { key: 'Enter', keyCode: 13 });
    const first = view.state.selection.main.from;
    fireEvent.keyDown(field(), { key: 'Enter', keyCode: 13 });
    expect(view.state.selection.main.from).not.toBe(first);
    expect(field()).not.toBeNull();

    const documentEscape = vi.fn();
    document.addEventListener('keydown', documentEscape);
    fireEvent.keyDown(field(), { key: 'Escape' });
    document.removeEventListener('keydown', documentEscape);
    expect(field()).toBeNull();
    expect(documentEscape).not.toHaveBeenCalled();
  });
});
