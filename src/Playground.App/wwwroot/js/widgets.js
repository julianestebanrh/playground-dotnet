import { html, useState, useEffect, useRef, cx, icon } from './ui.js';

/** Click-to-open menu that closes on outside click / Escape. `children` is a function receiving close(). */
export function Dropdown({ trigger, children, right, className }) {
  const [open, setOpen] = useState(false);
  const ref = useRef(null);
  useEffect(() => {
    if (!open) return;
    const away = (e) => { if (ref.current && !ref.current.contains(e.target)) setOpen(false); };
    const esc = (e) => { if (e.key === 'Escape') setOpen(false); };
    document.addEventListener('mousedown', away);
    document.addEventListener('keydown', esc);
    return () => { document.removeEventListener('mousedown', away); document.removeEventListener('keydown', esc); };
  }, [open]);
  return html`<div class=${cx('select', className)} ref=${ref}>
    <div onClick=${() => setOpen(!open)}>${trigger(open)}</div>
    ${open && html`<div class=${cx('menu', right && 'right')}>${children(() => setOpen(false))}</div>`}
  </div>`;
}

export function Switch({ on, onChange, title }) {
  return html`<button class=${cx('switch', on && 'on')} role="switch" aria-checked=${on} title=${title} onClick=${(e) => { e.stopPropagation(); onChange(!on); }}></button>`;
}

export function Empty({ icn, title, children }) {
  return html`<div class="empty"><div class="big">${icon(icn || 'sparkles')}</div><b>${title}</b>${children}</div>`;
}

/** Streams NDJSON log events into a scrolling box. */
export function LogBox({ text }) {
  const ref = useRef(null);
  useEffect(() => { if (ref.current) ref.current.scrollTop = ref.current.scrollHeight; }, [text]);
  return html`<div class="log" ref=${ref}>${text}</div>`;
}
