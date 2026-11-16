import EditModal from './EditModal';
import { EditorView } from '@uiw/react-codemirror';
import { readFileSync } from 'node:fs';
import { resolve } from 'node:path';
import React from 'react';
import { fireEvent, render, screen, waitFor } from '@testing-library/react';
import { getYaml, getYamlLocation, validateYaml } from '../../../lib/options';

vi.mock('../../../lib/options', () => ({
  getYaml: vi.fn(),
  getYamlLocation: vi.fn(),
  updateYaml: vi.fn(),
  validateYaml: vi.fn(),
}));

// Nearest scroll container of a sticky element. semantic-ui's
// `.ui.modal .scrolling.content { overflow: auto }` is not loaded in jsdom,
// so the `scrolling` class stands in for it.
const scrollContainerOf = (element) => {
  for (let node = element.parentElement; node; node = node.parentElement) {
    if (!['', 'visible'].includes(getComputedStyle(node).overflow)) return node;
    if (node.classList.contains('scrolling')) return node;
  }

  return null;
};

describe('EditModal search panel', () => {
  it('keeps the search panel open and pinned to the scrolling modal content while pressing Enter', async () => {
    const style = document.createElement('style');
    style.textContent = readFileSync(resolve(__dirname, '../System.css'), 'utf8');
    document.head.append(style);
    getYaml.mockResolvedValue(
      Array.from({ length: 200 }, (_, index) => `key${index}: foo\n`).join(''),
    );
    getYamlLocation.mockResolvedValue('/app/slskd.yml');
    validateYaml.mockResolvedValue('');

    render(<EditModal onClose={vi.fn()} open theme="dark" />);
    await screen.findByText(/\/app\/slskd\.yml/u);
    const content = document.querySelector('.cm-content');
    await waitFor(() => expect(EditorView.findFromDOM(content).state.doc.lines).toBe(201));

    // Type once so EditModal validates and re-renders around the editor.
    const view = EditorView.findFromDOM(content);
    view.dispatch({ changes: { from: 0, insert: '# edited\n' } });
    await waitFor(() => expect(validateYaml).toHaveBeenCalledTimes(1));

    fireEvent.keyDown(content, { ctrlKey: true, key: 'f' });
    const field = () => document.querySelector('.cm-search input[name="search"]');
    expect(field()).not.toBeNull();

    fireEvent.change(field(), { target: { value: 'foo' } });
    const visited = new Set();
    for (let press = 0; press < 5; press += 1) {
      fireEvent.keyDown(field(), { key: 'Enter', keyCode: 13 });
      visited.add(view.state.selection.main.from);
      expect(field()).not.toBeNull();
    }

    expect(visited.size).toBe(5);
    expect(screen.getByText('Save').closest('button')).not.toBeDisabled();

    // `.cm-panels` is position: sticky; bottom: 0. It only stays in view when its
    // scroll container is the element that actually scrolls: the modal content.
    const panels = field().closest('.cm-panels');
    expect(scrollContainerOf(panels)).toBe(
      document.querySelector('.ui.modal .scrolling.content'),
    );
    style.remove();
  });
});
