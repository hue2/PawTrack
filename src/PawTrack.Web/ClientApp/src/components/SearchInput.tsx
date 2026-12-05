import { useEffect, useRef, useState } from 'react';

interface SearchInputProps {
  label: string;
  placeholder: string;
  value: string;
  onChange: (value: string) => void;
  maxLength?: number;
}

const DEBOUNCE_MS = 300;

// Holds the typed text locally and reports it once typing pauses, so each keystroke isn't a request.
export default function SearchInput({ label, placeholder, value, onChange, maxLength = 100 }: SearchInputProps) {
  const [text, setText] = useState(value);
  // Callers pass a new onChange each render; keeping it in a ref stops a re-render from restarting the timer.
  const onChangeRef = useRef(onChange);
  onChangeRef.current = onChange;

  // Follow the URL when it changes from outside, e.g. the back button.
  useEffect(() => setText(value), [value]);

  useEffect(() => {
    if (text.trim() === value) return;
    const timer = setTimeout(() => onChangeRef.current(text.trim()), DEBOUNCE_MS);
    return () => clearTimeout(timer);
  }, [text, value]);

  return (
    <div className="col-12 col-sm-6 col-lg-4">
      <input
        type="search"
        aria-label={label}
        className="form-control form-control-sm"
        placeholder={placeholder}
        maxLength={maxLength}
        value={text}
        onChange={(e) => setText(e.target.value)}
      />
    </div>
  );
}
