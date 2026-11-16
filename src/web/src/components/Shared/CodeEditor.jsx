import {
  defaultHighlightStyle,
  StreamLanguage,
  syntaxHighlighting,
} from '@codemirror/language';
import { yaml } from '@codemirror/legacy-modes/mode/yaml';
import CodeMirror, { ViewPlugin } from '@uiw/react-codemirror';
import React, { useCallback, useRef } from 'react';

// An Escape CodeMirror already handled (closing the search panel) must not also
// reach the document-level Escape handler of an enclosing semantic-ui Modal.
const keepHandledEscape = ViewPlugin.define((view) => {
  const onKeyDown = (event) => {
    if (event.key === 'Escape' && event.defaultPrevented) {
      event.stopPropagation();
    }
  };

  view.dom.addEventListener('keydown', onKeyDown);
  return { destroy: () => view.dom.removeEventListener('keydown', onKeyDown) };
});

// Module-level so the identity is stable: @uiw/react-codemirror reconfigures the
// editor whenever `extensions` or `onChange` change, and that reconfigure drops
// the Ctrl+F search panel (CodeMirror adds it later via StateEffect.appendConfig).
const extensions = [
  StreamLanguage.define(yaml),
  syntaxHighlighting(defaultHighlightStyle, { fallback: true }),
  keepHandledEscape,
];

const CodeEditor = ({ onChange = () => {}, theme, value, ...rest }) => {
  console.log(defaultHighlightStyle);

  const onChangeRef = useRef(onChange);
  onChangeRef.current = onChange;
  const handleChange = useCallback(
    (newValue) => onChangeRef.current(newValue),
    [],
  );

  return (
    <CodeMirror
      extensions={extensions}
      onChange={handleChange}
      theme={theme}
      value={value}
      {...rest}
    />
  );
};

export default CodeEditor;
