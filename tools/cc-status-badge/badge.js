;(function () {
  'use strict';
  // Claude Code webview status badge (RUNNING / IDLE).
  // Appended to webview/index.js by apply.ps1. Never throws into the host bundle.
  try {
    if (window.__ccStatusBadge) return;

    // Asymmetric debounce: turn on quickly, turn off slowly so the short gaps
    // between tool calls do not make the badge flicker.
    var ON_DELAY_MS = 120;
    var OFF_DELAY_MS = 700;
    var EVAL_THROTTLE_MS = 50;

    // Busy markers found in the 2.1.3xx bundle:
    //   spinnerRow_xxx > div > (child only while visiblyBusy)
    //     The inner div has no class in the chat module (its CSS module has no
    //     "spinner" key), so match it structurally, not by class name.
    //   send button renders stopIcon_xxx instead of sendIcon_xxx while busy
    // The hash suffix changes per release, so match by class prefix.
    // spinner_xxx classes elsewhere (session list, output panel) are not used
    // on purpose: they can show other sessions' activity.
    var BUSY_SELECTOR = [
      '[class*="spinnerRow_"] > * > *',
      '[class*="stopIcon_"]',
      'button[aria-label="Stop"]',
      'button[title="Stop"]'
    ].join(',');

    var badge = null;
    var label = null;
    var shown = null;
    var pendingTarget = null;
    var pendingTimer = 0;
    var evalTimer = 0;

    function build() {
      badge = document.createElement('div');
      badge.id = 'cc-status-badge';
      badge.setAttribute('aria-hidden', 'true');
      var dot = document.createElement('span');
      dot.className = 'cc-dot';
      label = document.createElement('span');
      label.className = 'cc-label';
      badge.appendChild(dot);
      badge.appendChild(label);
    }

    function ensureAttached() {
      if (!document.body) return false;
      if (!badge) build();
      if (badge.parentNode !== document.body) document.body.appendChild(badge);
      return true;
    }

    function rawState() {
      return document.querySelector(BUSY_SELECTOR) ? 'running' : 'idle';
    }

    function commit(state) {
      shown = state;
      badge.setAttribute('data-state', state);
      label.textContent = state === 'running' ? 'RUNNING' : 'IDLE';
    }

    function cancelPending() {
      if (pendingTimer) clearTimeout(pendingTimer);
      pendingTimer = 0;
      pendingTarget = null;
    }

    function confirmPending() {
      var target = pendingTarget;
      pendingTimer = 0;
      pendingTarget = null;
      if (rawState() === target) commit(target);
      else evaluate();
    }

    function evaluate() {
      evalTimer = 0;
      if (!ensureAttached()) return;
      var raw = rawState();
      if (shown === null) { commit(raw); return; }
      if (raw === shown) { cancelPending(); return; }
      if (pendingTarget === raw) return;
      cancelPending();
      pendingTarget = raw;
      pendingTimer = setTimeout(confirmPending, raw === 'running' ? ON_DELAY_MS : OFF_DELAY_MS);
    }

    function schedule() {
      if (!evalTimer) evalTimer = setTimeout(evaluate, EVAL_THROTTLE_MS);
    }

    function onMutations(list) {
      for (var i = 0; i < list.length; i++) {
        if (!badge || !badge.contains(list[i].target)) { schedule(); return; }
      }
    }

    function start() {
      var observer = new MutationObserver(onMutations);
      observer.observe(document.body, {
        childList: true,
        subtree: true,
        attributes: true,
        attributeFilter: ['class', 'aria-label', 'title']
      });
      document.addEventListener('visibilitychange', schedule);
      evaluate();
    }

    window.__ccStatusBadge = {
      state: function () { return shown; },
      raw: rawState,
      selector: BUSY_SELECTOR
    };

    if (document.body) start();
    else document.addEventListener('DOMContentLoaded', start, { once: true });
  } catch (e) {
    try { console.warn('[ WARN ] cc-status-badge disabled:', e); } catch (_) { }
  }
})();
