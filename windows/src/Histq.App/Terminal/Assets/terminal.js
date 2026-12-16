// The terminal page (TerminalWebView.cs): xterm.js 6.0.0 with @xterm/addon-fit 0.11.0, @xterm/addon-webgl 0.19.0
// and @xterm/addon-web-links 0.12.0 (UMD bundles, see THIRD-PARTY-NOTICES.txt). Option and API names checked against
// those packages' typings. Mac: SwiftTerm in App/Terminal/TerminalPanel.swift, colours from App/GlassStyle.swift
// 259-283 at ee39bcc.
//
// Host -> page (JSON data only, never script): init {options, replay, buildNumber}, output {data, n, g},
// replay-end (once per load), setOptions {options: the changed keys only}, paste {data}, focus. Page -> host:
// resize {cols, rows}, ready, replay-done, input {data, binary?}, ack {n, g} (after xterm's write callback),
// open-link {uri}, copy {text}, shortcut {name} ("paste": the host reads the clipboard and answers with paste; the
// app keys below: the host runs their command), focus-state {has} (xterm's textarea has the focus and the page the OS
// focus: on the window's and the textarea's focus and blur, and a frame after the host's focus).
// Output from the shell is untrusted: OSC 52 is swallowed, titles (OSC 0/2) and OSC 7 have no listener, and links
// (OSC 8 and plain-text URLs) reach the host only on Ctrl+click and only for http/https.
'use strict';
(() => {
  const view = window.chrome && window.chrome.webview;
  if (!view) return;

  // Read by QA probes through the DevTools protocol; nothing here is sent to the host.
  const counters = { osc52: 0, csp: 0, contextLoss: 0, renderer: 'none' };
  globalThis.histqTerminal = { counters, get term() { return term; } };
  document.addEventListener('securitypolicyviolation', () => { counters.csp++; });

  // Clipboard and dropped text reach the shell only through the host's filtered paste (TerminalPaste.Safe):
  // the browser's own paste (Shift+Insert and any other native trigger) and drag-and-drop are stopped here, in the
  // capture phase, before xterm's textarea handler pastes the raw text (xterm.js 6.0.0 does not filter ESC[201~). A
  // native paste asks the host instead, as Ctrl+V does.
  document.addEventListener('paste', (e) => {
    e.preventDefault();
    e.stopImmediatePropagation();
    if (term) post({ type: 'shortcut', name: 'paste' });
  }, true);
  for (const kind of ['drop', 'dragover']) {
    document.addEventListener(kind, (e) => { e.preventDefault(); e.stopImmediatePropagation(); }, true);
  }

  // GlassStyle.terminal*: the foreground is white 0.86 over the background, pre-blended (opaque) so both renderers
  // draw the same colour.
  const theme = {
    background: '#252527', foreground: '#E0E0E1', cursor: '#2F86FB', cursorAccent: '#252527',
    selectionBackground: 'rgba(255, 255, 255, 0.22)',
    black: '#1C1C1E', red: '#F0605C', green: '#5CC98A', yellow: '#F2B630',
    blue: '#5E8EF0', magenta: '#E260B0', cyan: '#4FB8D6', white: '#D1D1D6',
    brightBlack: '#636366', brightRed: '#FF7B77', brightGreen: '#7FE0A5', brightYellow: '#FFCB5C',
    brightBlue: '#82A9FF', brightMagenta: '#F07FC4', brightCyan: '#74CFE8', brightWhite: '#FFFFFF',
  };

  // UTF-16 units per input message: at most 48 KB of UTF-8, under the host's 64 KB cap.
  const inputUnits = 16384;
  // The host's cap on a copy message's text (UTF-16 units).
  const copyUnits = 1024 * 1024;
  const container = document.getElementById('terminal');
  let term = null;
  let fit = null;
  let sentCols = 0;
  let sentRows = 0;
  let fitQueued = false;
  let replayEnded = false;

  const post = (message) => view.postMessage(message);

  // Whether typed keys reach xterm: the DOM focus alone reads true while the OS focus is outside the page.
  const postFocus = () => {
    if (term) post({ type: 'focus-state', has: document.hasFocus() && document.activeElement === term.textarea });
  };

  const isWebLink = (text) => {
    try {
      const url = new URL(text);
      return url.protocol === 'http:' || url.protocol === 'https:';
    } catch {
      return false;
    }
  };

  const openLink = (event, uri) => {
    if (event && event.ctrlKey && typeof uri === 'string' && isWebLink(uri)) post({ type: 'open-link', uri });
  };

  // Prefs (TerminalPanel.swift 201-237): cursor without blink; bold off draws bold cells at the normal weight and
  // normal colour. Only the keys present in o (setOptions sends the changed ones; init sends all).
  const terminalOptions = (o) => {
    const out = {};
    const has = (key) => Object.hasOwn(o, key);
    if (has('fontFamily')) {
      const family = o.fontFamily;
      out.fontFamily = typeof family === 'string' && family ? family : 'Cascadia Mono, Consolas, monospace';
    }
    if (has('fontSize')) {
      const size = Number(o.fontSize);
      out.fontSize = size >= 6 && size <= 72 ? size : 12;
    }
    if (has('cursorStyle')) {
      out.cursorStyle = o.cursorStyle === 'underline' || o.cursorStyle === 'bar' ? o.cursorStyle : 'block';
    }
    if (has('scrollback')) {
      const scrollback = Number(o.scrollback);
      out.scrollback = Number.isInteger(scrollback) && scrollback >= 0 ? scrollback : 10000;
    }
    if (has('boldText')) {
      const bold = o.boldText === true;
      out.fontWeightBold = bold ? 'bold' : 'normal';
      out.drawBoldTextInBrightColors = bold;
    }
    return out;
  };

  // A page whose init lacks a key draws it as the Settings defaults.
  const defaultOptions = { fontFamily: '', fontSize: 12, cursorStyle: 'block', scrollback: 10000, boldText: false };

  const postInput = (data, binary) => {
    for (let i = 0; i < data.length;) {
      let end = Math.min(i + inputUnits, data.length);
      const last = data.charCodeAt(end - 1);
      if (end < data.length && last >= 0xD800 && last <= 0xDBFF) end--;
      const chunk = data.slice(i, end);
      post(binary ? { type: 'input', data: chunk, binary: true } : { type: 'input', data: chunk });
      i = end;
    }
  };

  // The app keys while the terminal has the focus (README Decisions; the host's handlers leave every key to the shell
  // then): Ctrl+` (VK_OEM_3, or the key whose character is a backtick), Ctrl+Tab / Ctrl+Shift+Tab, Ctrl+Shift+N/T/W,
  // Ctrl+, and Ctrl+1…9, by virtual-key code. Every other Ctrl key (Ctrl+W, Ctrl+T, Ctrl+Q, …) goes to the shell.
  const appKey = (e) => {
    const k = e.keyCode;
    if (e.shiftKey) {
      if (k === 9) return 'prev-tab';
      if (k === 78) return 'new-window';
      if (k === 84) return 'reopen-tab';
      if (k === 87) return 'close-window';
      return null;
    }
    if (k === 192 || e.key === '`') return 'toggle-terminal';
    if (k === 9) return 'next-tab';
    if (k === 188) return 'settings';
    if (k >= 49 && k <= 57) return 'tab-' + (k - 48);
    return null;
  };

  // Copy and paste (README Decisions): Ctrl+C copies a selection (without one, ^C goes to the shell) and Ctrl+Shift+C
  // copies; Ctrl+V and Ctrl+Shift+V ask the host to paste (its clipboard, back through term.paste). The browser's own
  // paste is prevented, so nothing is pasted twice. An app key goes to the host as a shortcut, once per press (a held
  // key repeats only the tab cycling), and never to the shell or the browser.
  const onKey = (e) => {
    if (!e.ctrlKey || e.altKey || e.metaKey) return true;
    const app = appKey(e);
    if (app) {
      if (e.type === 'keydown') {
        e.preventDefault();
        if (!e.repeat || app === 'next-tab' || app === 'prev-tab') post({ type: 'shortcut', name: app });
      }
      return false;
    }
    // The key's virtual-key code: C and V on any keyboard layout.
    const paste = e.keyCode === 86;
    const copy = e.keyCode === 67 && (e.shiftKey || term.hasSelection());
    if (!paste && !copy) return true;
    if (e.type === 'keydown') {
      e.preventDefault();
      if (paste) {
        post({ type: 'shortcut', name: 'paste' });
      } else if (term.hasSelection()) {
        let text = term.getSelection();
        if (text.length > copyUnits) {
          const last = text.charCodeAt(copyUnits - 1);
          text = text.slice(0, last >= 0xD800 && last <= 0xDBFF ? copyUnits - 1 : copyUnits);
        }
        post({ type: 'copy', text });
        term.clearSelection();
      }
    }
    return false;
  };

  // A zero-size container (a collapsed drawer) keeps the last size: the fit addon's minimum would reflow the shell.
  const fitNow = () => {
    const box = container.getBoundingClientRect();
    if (!term || box.width < 1 || box.height < 1) return;
    fit.fit();
    if (term.cols !== sentCols || term.rows !== sentRows) {
      sentCols = term.cols;
      sentRows = term.rows;
      post({ type: 'resize', cols: sentCols, rows: sentRows });
    }
  };

  const queueFit = () => {
    if (fitQueued) return;
    fitQueued = true;
    requestAnimationFrame(() => {
      fitQueued = false;
      fitNow();
    });
  };

  const useWebgl = () => {
    try {
      const webgl = new WebglAddon.WebglAddon();
      webgl.onContextLoss(() => {
        counters.contextLoss++;
        counters.renderer = 'dom';
        webgl.dispose();
      });
      term.loadAddon(webgl);
      counters.renderer = 'webgl';
    } catch {
      counters.renderer = 'dom';
    }
  };

  const init = (m) => {
    if (term) return;
    const build = Number(m.buildNumber);
    term = new Terminal({
      fontWeight: 'normal',
      cursorBlink: false,
      ...terminalOptions({ ...defaultOptions, ...(m.options && typeof m.options === 'object' ? m.options : {}) }),
      theme,
      windowsPty: Number.isInteger(build) && build > 0 ? { backend: 'conpty', buildNumber: build } : { backend: 'conpty' },
      linkHandler: { activate: openLink, allowNonHttpProtocols: false },
    });
    // OSC 52 (clipboard): handled, no effect.
    term.parser.registerOscHandler(52, () => {
      counters.osc52++;
      return true;
    });
    term.attachCustomKeyEventHandler(onKey);
    term.onData((data) => postInput(data, false));
    term.onBinary((data) => postInput(data, true));
    fit = new FitAddon.FitAddon();
    term.loadAddon(fit);
    term.loadAddon(new WebLinksAddon.WebLinksAddon(openLink));
    term.open(container);
    for (const kind of ['focus', 'blur']) {
      window.addEventListener(kind, postFocus);
      term.textarea.addEventListener(kind, postFocus);
    }
    useWebgl();
    fitNow();
    new ResizeObserver(queueFit).observe(container);
    post({ type: 'ready' });
    // Nothing to replay: input may reach the shell at once.
    if (m.replay !== true) post({ type: 'replay-done' });
  };

  view.addEventListener('message', (e) => {
    const m = e.data;
    if (!m || typeof m !== 'object') return;
    switch (m.type) {
      case 'init':
        init(m);
        break;
      case 'output':
        if (term && typeof m.data === 'string') {
          const { n, g } = m;
          term.write(m.data, () => post({ type: 'ack', n, g }));
        }
        break;
      case 'replay-end':
        // After every replayed byte is parsed (writes complete in order); once per page.
        if (term && !replayEnded) {
          replayEnded = true;
          term.write('', () => post({ type: 'replay-done' }));
        }
        break;
      case 'paste':
        if (term && typeof m.data === 'string') term.paste(m.data);
        break;
      case 'focus':
        if (term) {
          term.focus();
          requestAnimationFrame(postFocus);
        }
        break;
      case 'setOptions':
        // Each changed option alone (setting the font clears the selection); a new cell size fits the grid again,
        // whose resize reaches the pseudo console.
        if (term && m.options && typeof m.options === 'object') {
          const changed = terminalOptions(m.options);
          for (const [key, value] of Object.entries(changed)) {
            if (term.options[key] !== value) term.options[key] = value;
          }
          if (Object.hasOwn(changed, 'fontFamily') || Object.hasOwn(changed, 'fontSize')) queueFit();
        }
        break;
      default:
        break;
    }
  });
})();
