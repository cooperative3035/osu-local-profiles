/**
 * The search box at the top of Settings, after osu!lazer's: every page at once, narrowed to what
 * matches as it is typed.
 *
 * A setting is found by its own words (its name, hint, choices and placeholders, in the page's
 * language) or by the heading or page it is under, which shows all of that. It is found where it
 * is, not copied: the control in the results is the control itself.
 */

/** Accents, case and American or British spelling make no difference. */
export const plain = (text) =>
  text.normalize('NFD').replace(/\p{M}/gu, '').toLowerCase().replace(/\s+/g, ' ').replace(/(col|fav)our/g, '$1or');

export const searchWords = (query) => plain(query).trim().split(' ').filter(Boolean);

/** Every word somewhere in `text`, in any order. */
export const matchesAll = (words, text) => words.every((word) => plain(text).includes(word));

/** Parts that only hold others: looked inside rather than matched whole. */
const WRAPPER = '.profile-section, .settings-subsection, .removed-scores, .pp-source, .pp-rosu, #importedList';
const HEADING = '.settings-group, .identity-heading, .settings-page__title';
/** A line about the setting before it. */
const FOOTNOTE = '.setting__hint, .profile-hint';
/** Lists of the player's own things: a beatmap called "Reset" is not a setting. */
const LISTS = '.removed-list, .profile-list, .folder-list, #importedRows, .data-folder-path';

/** Everything a setting says, its placeholders and choices included. */
function wordsOf(el) {
  if (el.matches(LISTS)) return '';
  const said = [el.dataset.search ?? ''];
  const walk = (node) => {
    if (node.nodeType === Node.TEXT_NODE) said.push(node.data);
    if (node.nodeType !== Node.ELEMENT_NODE || node.matches(LISTS)) return;
    said.push(node.getAttribute('placeholder') ?? '', node.getAttribute('aria-label') ?? '', node.dataset.search ?? '');
    for (const child of node.childNodes) walk(child);
  };
  walk(el);
  return said.join(' ');
}

/** A page as groups: a heading, if there is one, and the settings under it. */
function groupsOf(page) {
  const groups = [{ heading: null, blocks: [] }];
  const add = (parent) => {
    for (const el of parent.children) {
      const group = groups.at(-1);
      if (el.matches(HEADING)) groups.push({ heading: el, blocks: [] });
      else if (el.matches(WRAPPER)) add(el);
      else if (el.matches(FOOTNOTE) && group.blocks.length > 0) group.blocks.at(-1).push(el);
      else group.blocks.push([el]);
    }
  };
  add(page);
  return groups;
}

const MISS = 'settings-miss';

/** Show what matches on one page. Whether anything did. */
function filterPage(page, title, words) {
  const all = matchesAll(words, title);
  let any = false;
  for (const { heading, blocks } of groupsOf(page)) {
    const about = heading?.textContent ?? '';
    const whole = all || (about !== '' && matchesAll(words, about));
    let shown = false;
    for (const block of blocks) {
      // Words may be split between the heading and the setting: "reset index", "pages connect".
      const hit = whole || (block.some((el) => !el.hidden) && matchesAll(words, `${about} ${block.map(wordsOf).join(' ')}`));
      for (const el of block) el.classList.toggle(MISS, !hit);
      shown ||= hit && block.some((el) => !el.hidden);
    }
    heading?.classList.toggle(MISS, !shown);
    any ||= shown;
  }
  // A wrapper with nothing left in it would still draw its rule and its space.
  for (const wrapper of [...page.querySelectorAll(WRAPPER)].reverse()) {
    wrapper.classList.toggle(MISS, ![...wrapper.children].some((el) => !el.classList.contains(MISS)));
  }
  return any;
}

/** Mark the words found, where the browser can do so without touching the page. */
function highlight(root, words) {
  if (!globalThis.CSS?.highlights || typeof Highlight === 'undefined') return;
  CSS.highlights.delete('settings-search');
  if (words.length === 0) return;
  const ranges = [];
  const walker = document.createTreeWalker(root, NodeFilter.SHOW_TEXT);
  for (let node = walker.nextNode(); node; node = walker.nextNode()) {
    const text = node.data.toLowerCase();
    for (const word of words) {
      for (let at = text.indexOf(word); at >= 0; at = text.indexOf(word, at + word.length)) {
        const range = new Range();
        range.setStart(node, at);
        range.setEnd(node, at + word.length);
        ranges.push(range);
      }
    }
  }
  CSS.highlights.set('settings-search', new Highlight(...ranges));
}

/**
 * Wire the box up. `load` fills in every page's own details once a search starts, and `close`
 * goes back to the page that was open. Answers `{ clear, active }`.
 */
export function bindSettingsSearch({ input, pages, nav, empty, load, close }) {
  let searching = false;

  const navItem = (page) => nav.querySelector(`[data-settings-page="${page.dataset.page}"]`);
  const titleOf = (page) => (navItem(page)?.querySelector('[data-i18n]') ?? navItem(page))?.textContent ?? '';

  function reset() {
    searching = false;
    pages.classList.remove('settings__pages--searching');
    empty.hidden = true;
    for (const el of pages.querySelectorAll(`.${MISS}`)) el.classList.remove(MISS);
    for (const item of nav.children) item.classList.remove('settings-nav__item--missing');
    highlight(pages, []);
  }

  function apply({ keepScroll = false } = {}) {
    const words = searchWords(input.value);
    if (words.length === 0) {
      if (!searching) return;
      reset();
      close();
      return;
    }
    if (!searching) {
      searching = true;
      pages.classList.add('settings__pages--searching');
      // Some settings show only once the app has answered, so the search is run again on those.
      void load().then(() => {
        if (searching) apply({ keepScroll: true });
      });
    }
    let any = false;
    for (const page of pages.querySelectorAll('.settings-page')) {
      const title = titleOf(page);
      page.dataset.title = title;
      const hit = filterPage(page, title, words);
      page.hidden = !hit;
      const item = navItem(page);
      item?.classList.toggle('settings-nav__item--missing', !hit);
      item?.classList.remove('settings-nav__item--active');
      item?.removeAttribute('aria-current');
      any ||= hit;
    }
    empty.hidden = any;
    if (!keepScroll) pages.scrollTop = 0;
    highlight(pages, words);
  }

  input.addEventListener('input', () => apply());
  input.addEventListener('keydown', (e) => {
    // Escape empties the box first; a second one closes Settings, as ever.
    if (e.key !== 'Escape' || input.value === '') return;
    e.preventDefault();
    e.stopPropagation();
    input.value = '';
    apply();
  });

  return {
    active: () => searching,
    clear() {
      input.value = '';
      if (searching) reset();
    },
  };
}
