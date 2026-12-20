import { html, render } from './ui.js';
import { App } from './app.js';
import { boot, applyTheme } from './store.js';

applyTheme();
render(html`<${App} />`, document.getElementById('app'));
boot();
