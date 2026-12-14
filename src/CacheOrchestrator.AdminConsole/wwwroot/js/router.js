/**
 * Hash-based SPA router helpers.
 * Routes look like `#/endpoints?sort=requests&search=hello`.
 */

import { $, main } from "./dom.js";
import { esc } from "./format.js";

// A hash can be visited more than once while an earlier request is still in flight.
let generation = 0;

export function currentNavigation() {
  const started = generation;
  const hash = location.hash;
  return () => generation === started && location.hash === hash;
}

export function beginNavigation() {
  generation++;
  return currentNavigation();
}

/** Parse `location.hash` into path + URLSearchParams. */
export function parseHash() {
  const raw = (location.hash || "#/overview").replace(/^#\/?/, "");
  const [pathPart, queryPart] = raw.split("?");
  const path = (pathPart || "overview").replace(/\/$/, "") || "overview";
  const params = new URLSearchParams(queryPart || "");
  return { path, params };
}

/**
 * Navigate by setting location.hash (triggers hashchange → route()).
 * Empty/null params are omitted from the query string.
 */
export function navigate(path, params = {}) {
  const q = new URLSearchParams();
  for (const [k, v] of Object.entries(params)) {
    if (v != null && v !== "") q.set(k, v);
  }
  const qs = q.toString();
  location.hash = "#/" + path + (qs ? "?" + qs : "");
}

/** Highlight the active top-nav item from the first path segment. */
export function setNavActive(path) {
  const root = path.split("/")[0] || "overview";
  document.querySelectorAll(".app-nav a").forEach((a) => {
    a.classList.toggle("active", a.dataset.nav === root);
  });
}

/**
 * Breadcrumb under chrome: [{ label, href? }, ...].
 * Hidden for a single segment or empty (active nav is enough; detail pages use the card title).
 */
export function setBreadcrumb(parts) {
  const el = $("#breadcrumb");
  if (!el) return;
  // Hide single-segment crumbs (page name only) — menu already shows the active page.
  if (!parts || !parts.length || parts.length === 1) {
    el.innerHTML = "";
    el.hidden = true;
    return;
  }
  el.hidden = false;
  el.innerHTML = parts.map((p, i) => {
    if (p.href && i < parts.length - 1)
      return `<a href="${esc(p.href)}">${esc(p.label)}</a>`;
    return `<span>${esc(p.label)}</span>`;
  }).join(" <span class='muted'>/</span> ");
}

export { main, $ };
