/* FT-TAK site: shared behaviour (every page).
   1. Header: .scrolled border once the page moves
   2. Mobile nav: burger, focus management, Esc / outside click / focus-out close, scroll lock
   3. Scroll reveal (.reveal -> .in)
   4. Off-screen animation pause hook
        Markup: add data-pause-offscreen to any element whose CSS animations
        should stop while it is off-screen or the tab is hidden. site.js toggles
        .is-paused on it, and site.css pauses every animation inside .is-paused.
        JS:     window.FTTAK.pause.observe(el, function (paused) { ... })
                registers an element added later and/or gets a callback for
                JS-driven loops. window.FTTAK.pause.unobserve(el) stops it.
   Page demo scripts (typed quickstart, timeline, geofence, audit) stay inline in their pages. */
(function () {
  'use strict';

  var doc = document;
  var reduceMotion = !!(window.matchMedia && window.matchMedia('(prefers-reduced-motion: reduce)').matches);
  var hasIO = 'IntersectionObserver' in window;

  /* ---- 1. header border ---- */
  var nav = doc.getElementById('nav');
  if (nav) {
    var onScroll = function () { nav.classList.toggle('scrolled', window.scrollY > 8); };
    onScroll();
    window.addEventListener('scroll', onScroll, { passive: true });
  }

  /* ---- 2. mobile nav ---- */
  var burger = nav && nav.querySelector('.nav-burger');
  var panel = burger && doc.getElementById(burger.getAttribute('aria-controls'));
  if (nav && burger && panel) {
    var isOpen = function () { return nav.classList.contains('nav-open'); };
    var open = function () {
      nav.classList.add('nav-open');
      burger.setAttribute('aria-expanded', 'true');
      doc.body.classList.add('nav-locked');
      var first = panel.querySelector('a');
      if (first) first.focus();
    };
    var close = function (returnFocus) {
      if (!isOpen()) return;
      nav.classList.remove('nav-open');
      burger.setAttribute('aria-expanded', 'false');
      doc.body.classList.remove('nav-locked');
      if (returnFocus) burger.focus();
    };
    burger.addEventListener('click', function () { if (isOpen()) close(true); else open(); });
    panel.addEventListener('click', function (e) { if (e.target.closest('a')) close(false); });
    doc.addEventListener('keydown', function (e) {
      if (e.key === 'Escape' && isOpen()) { e.preventDefault(); close(true); }
    });
    /* a tap on the dimmed page closes the menu without activating what is underneath */
    doc.addEventListener('click', function (e) {
      if (isOpen() && !nav.contains(e.target)) { e.preventDefault(); e.stopPropagation(); close(true); }
    }, true);
    nav.addEventListener('focusout', function (e) {
      if (isOpen() && e.relatedTarget && !nav.contains(e.relatedTarget)) close(false);
    });
    if (window.matchMedia) {
      var desktop = window.matchMedia('(min-width: 961px)');
      var onBp = function () { if (desktop.matches) close(false); };
      if (desktop.addEventListener) desktop.addEventListener('change', onBp); else if (desktop.addListener) desktop.addListener(onBp);
    }
  }

  /* ---- 3. scroll reveal ---- */
  var reveals = doc.querySelectorAll('.reveal');
  if (hasIO && !reduceMotion) {
    var rio = new IntersectionObserver(function (entries) {
      entries.forEach(function (e) {
        if (e.isIntersecting) { e.target.classList.add('in'); rio.unobserve(e.target); }
      });
    }, { threshold: 0.12 });
    reveals.forEach(function (el) { rio.observe(el); });
  } else {
    reveals.forEach(function (el) { el.classList.add('in'); });
  }

  /* ---- 4. off-screen pause hook ---- */
  var targets = [];
  var apply = function (t) {
    var paused = doc.hidden || !t.visible;
    t.el.classList.toggle('is-paused', paused);
    if (t.cb && paused !== t.last) { t.last = paused; t.cb(paused); }
  };
  var find = function (el) {
    for (var i = 0; i < targets.length; i++) if (targets[i].el === el) return i;
    return -1;
  };
  var pio = hasIO ? new IntersectionObserver(function (entries) {
    entries.forEach(function (e) {
      var i = find(e.target);
      if (i !== -1) { targets[i].visible = e.isIntersecting; apply(targets[i]); }
    });
  }, { rootMargin: '120px 0px' }) : null;
  var observe = function (el, cb) {
    if (!el) return;
    var i = find(el);
    if (i !== -1) { if (cb) targets[i].cb = cb; return; }
    var t = { el: el, cb: cb || null, visible: true, last: null };
    targets.push(t);
    if (pio) pio.observe(el);
    apply(t);
  };
  var unobserve = function (el) {
    var i = find(el);
    if (i === -1) return;
    if (pio) pio.unobserve(el);
    el.classList.remove('is-paused');
    targets.splice(i, 1);
  };
  doc.addEventListener('visibilitychange', function () { targets.forEach(apply); });
  doc.querySelectorAll('[data-pause-offscreen]').forEach(function (el) { observe(el); });

  window.FTTAK = window.FTTAK || {};
  window.FTTAK.pause = { observe: observe, unobserve: unobserve };
  window.FTTAK.reducedMotion = reduceMotion;
})();
