/**
 * Settings -> Scores & pp -> Rank calculator: the rank a pp total has now, from the same place as
 * the profile's own rank, or had in a past month, from osu!track's updates
 * (dotnet/App/Http/RankEstimateApi.cs). With the osu! API connected, its rank in a country too.
 */
import { MODE_NAMES, countryName, fmt, monthName } from './format.js';
import { closeOnBackdrop } from './ui.js';
import { colourRank, rankTier } from './rank-tier.js';
import { t } from './i18n.js';

const $ = (id) => document.getElementById(id);

let mode = 0;
let rankMonths = [];
let profileCountry = '';
let osuApiConnected = false;
/** Counts the questions asked, so a late answer to an earlier one is dropped. */
let asked = 0;

async function ask(path, params) {
  const response = await fetch(`${path}?${new URLSearchParams(params)}`);
  if (!response.ok) throw new Error(`HTTP ${response.status}`);
  return response.json();
}

/** Months newest first, under their years, as a select's options. */
export function monthOptions(months) {
  return [...Map.groupBy(months.toReversed(), (m) => m.slice(0, 4))].map(([year, list]) => {
    const group = document.createElement('optgroup');
    group.label = year;
    group.append(...list.map((m) => new Option(monthName(m), m)));
    return group;
  });
}

function updateVariantOptions() {
  const isTitanic = $('rankCalculatorCustomServer').value === 'custom-titanic';
  for (const option of $('rankCalculatorCustomVariant').options)
    option.disabled = isTitanic && option.value !== 'vn';
  if (isTitanic) $('rankCalculatorCustomVariant').value = 'vn';
}

function selectedSource() {
  const source = $('rankCalculatorSource').value;
  if (source === 'custom-server') {
    const server = $('rankCalculatorCustomServer').value || 'custom-akatsuki';
    return server === 'custom-titanic' ? server : `${server}-${$('rankCalculatorCustomVariant').value || 'vn'}`;
  }
  return source;
}

function showSource(source) {
  const sourceSelect = $('rankCalculatorSource');
  const serverSelect = $('rankCalculatorCustomServer');
  const variantSelect = $('rankCalculatorCustomVariant');
  const monthSelect = $('rankCalculatorMonth');
  const isMonth = /^\d{4}-\d{2}$/.test(source);
  const isTrack = isMonth || source === 'osu-track';
  const isCustom = source.startsWith('custom-');
  sourceSelect.value = isTrack ? 'osu-track' : isCustom ? 'custom-server' : source;
  monthSelect.hidden = !isTrack;
  serverSelect.hidden = !isCustom;
  variantSelect.hidden = !isCustom;
  if (isMonth) monthSelect.value = source;
  if (isCustom) {
    const variant = /-(vn|rx|ap)$/.exec(source)?.[1];
    serverSelect.value = variant ? source.slice(0, -variant.length - 1) : source;
    variantSelect.value = variant ?? 'vn';
    updateVariantOptions();
  }
}

/** The months this mode has a curve for, and the countries. */
async function fillChoices(country, source) {
  const requestedMode = mode;
  const { months, countries } = await ask('/api/rank-choices', { mode: requestedMode });
  if (requestedMode !== mode) return;
  rankMonths = months;
  const month = $('rankCalculatorMonth');
  const chosen = month.value;
  month.replaceChildren(...monthOptions(months));
  month.value = months.includes(chosen) ? chosen : months[0] ?? '';
  showSource(source);

  const select = $('rankCalculatorCountrySelect');
  if (select.options.length > 1) return;
  const named = countries.map((code) => [code.toUpperCase(), countryName(code.toUpperCase())]);
  select.append(...named.sort((a, b) => a[1].localeCompare(b[1])).map(([code, name]) => new Option(name, code)));
  select.value = country?.toUpperCase() ?? '';
}

function clearResult() {
  asked++;
  $('rankCalculatorResult').hidden = true;
  $('rankCalculatorCalculate').disabled = false;
}

const inverseDirection = () => $('rankCalculatorDirection').querySelector('[data-direction="pp"]').getAttribute('aria-pressed') === 'true';

export function setRankCalculatorOsuApiConnected(connected) {
  osuApiConnected = connected === true;
  $('rankCalculatorOsuApi').disabled = !osuApiConnected;
}

function show(id, rank, tier, note) {
  const el = $(`rankCalculator${id}`);
  el.textContent = rank == null ? '-' : `#${fmt(rank)}`;
  colourRank(el, tier);
  $(`rankCalculator${id}Note`).textContent = note;
}

function customRankSourceName(source) {
  const variant = /-(vn|rx|ap)$/.exec(source)?.[1];
  const base = variant ? source.slice(0, -variant.length - 1) : source;
  const key = ({ 'custom-akatsuki': 'rank.fromAkatsuki', 'custom-realistik': 'rank.fromRealistik', 'custom-titanic': 'rank.fromTitanic', 'custom-gatari': 'rank.fromGatari', 'custom-ezppfarm': 'rank.fromEzppfarm' })[base];
  return `${t(key)}${variant ? ` (${variant})` : ''}`;
}

async function showGlobal(question, source, month) {
  let answer = null;
  try {
    answer = await ask('/api/rank-estimate', { ...question, source, month, country: profileCountry });
  } catch {
    /* said below */
  }
  return () => show('Global', answer?.rank, rankTier(answer?.rank, answer?.players),
    answer?.rank == null ? t(answer?.reason === 'beyond' ? 'rankCalculator.outsideRange' : 'rankCalculator.unavailable')
      : answer.source === 'osu-track' ? `osu!track, ${monthName(month)}`
      : answer.source === 'osu-api' ? t('osuApi.title')
      : answer.source.startsWith('custom-') ? customRankSourceName(answer.source) : t('installSettings.globalRankDumps'));
}

async function showCountry(question, country, place) {
  let answer = null;
  try {
    answer = await ask('/api/rank-country', { ...question, country });
  } catch {
    /* said below */
  }
  const name = countryName(country);
  const why = {
    connect: () => t('countryRank.connect', { place }),
    refused: () => t('countryRank.refused', { place }),
    beyond: () => t('countryRank.beyond', { country: name }),
    unavailable: () => t(answer?.source?.startsWith('custom-') ? 'countryRank.customUnavailable' : 'countryRank.unavailable'),
  }[answer?.reason] ?? (() => t('countryRank.unavailable'));
  return () => show('Country', answer?.rank, null, answer?.rank == null ? why() : name);
}

function updateDirection() {
  clearResult();
  const inverse = inverseDirection();
  const country = $('rankCalculatorUseCountry').checked;
  $('rankCalculatorPpField').hidden = inverse;
  $('rankCalculatorPp').disabled = inverse;
  $('rankCalculatorRankField').hidden = !inverse;
  $('rankCalculatorRank').disabled = !inverse;
  $('rankCalculatorRank').required = inverse;
  $('rankCalculatorMonth').disabled = inverse && country;
  const label = $('rankCalculatorResultLabel');
  const key = inverse ? 'rankCalculator.pp' : 'page.globalRanking';
  label.dataset.i18n = key;
  label.textContent = t(key);
}

async function showPp(rank, source, month, country, place) {
  let answer = null;
  try {
    answer = await ask('/api/rank-pp', { rank, mode, source, month, ...(country ? { country } : {}) });
  } catch { /* said below */ }
  return () => {
    const el = $('rankCalculatorGlobal');
    colourRank(el, null);
    el.textContent = answer?.pp == null ? '-' : `${fmt(answer.pp, 2)}pp`;
    const why = {
      connect: () => t('countryRank.connect', { place }),
      refused: () => t('countryRank.refused', { place }),
      beyond: () => t('rankCalculator.outsideRange'),
      unavailable: () => t(answer?.source?.startsWith('custom-') ? 'countryRank.customUnavailable' : 'countryRank.unavailable'),
    }[answer?.reason];
    $('rankCalculatorGlobalNote').textContent = answer?.pp == null ? (why?.() ?? t('rankCalculator.unavailable'))
      : country ? countryName(country) : answer.source === 'osu-track' ? `osu!track, ${monthName(month)}`
        : answer.source === 'osu-api' ? t('osuApi.title')
        : answer.source.startsWith('custom-') ? customRankSourceName(answer.source) : t('installSettings.globalRankDumps');
  };
}

/** `country` is the profile's own, to start from, and `place` where the osu! API is connected. */
export function openRankCalculator(currentMode, { country, place, source = 'dumps' }) {
  mode = currentMode;
  profileCountry = country ?? '';
  selectMode(mode);
  clearResult();
  const osuApiAvailable = osuApiConnected;
  $('rankCalculatorOsuApi').hidden = false;
  $('rankCalculatorOsuApi').disabled = !osuApiAvailable;
  $('rankCalculatorMode').textContent = MODE_NAMES[mode];
  $('rankCalculatorModal').hidden = false;
  updateDirection();
  (inverseDirection() ? $('rankCalculatorRank') : $('rankCalculatorPp')).focus();
  void fillChoices(country, source === 'osu-api' && !osuApiAvailable ? 'dumps' : source).catch(() => {});
  void ask('/api/osu-api', {}).then((state) => {
    setRankCalculatorOsuApiConnected(state.connected);
    if (rankCalculatorOpen() && source === 'osu-api' && state.connected) showSource('osu-api');
  }).catch(() => setRankCalculatorOsuApiConnected(false));

  $('rankCalculatorForm').onsubmit = async (event) => {
    event.preventDefault();
    clearResult();
    const question = asked;
    $('rankCalculatorCalculate').disabled = true;
    const source = selectedSource();
    const month = source === 'osu-track' ? $('rankCalculatorMonth').value : '';
    const params = { pp: $('rankCalculatorPp').value, mode, source };
    const inCountry = $('rankCalculatorUseCountry').checked;
    const inverse = inverseDirection();
    if (inverse) {
      const put = await showPp($('rankCalculatorRank').value, source, month,
        inCountry ? $('rankCalculatorCountrySelect').value : '', place);
      if (question !== asked) return;
      put();
      $('rankCalculatorCountryResult').hidden = true;
      $('rankCalculatorResult').hidden = false;
      $('rankCalculatorCalculate').disabled = false;
      return;
    }
    const answers = await Promise.all([
      showGlobal(params, source, month),
      ...(inCountry ? [showCountry(params, $('rankCalculatorCountrySelect').value, place)] : []),
    ]);
    if (question !== asked) return;
    for (const put of answers) put();
    $('rankCalculatorCountryResult').hidden = !inCountry;
    $('rankCalculatorResult').hidden = false;
    $('rankCalculatorCalculate').disabled = false;
  };
}

function selectMode(next) {
  mode = next;
  $('rankCalculatorMode').textContent = MODE_NAMES[mode];
  for (const button of $('rankCalculatorModes').querySelectorAll('button'))
    button.setAttribute('aria-pressed', String(Number(button.dataset.mode) === mode));
  clearResult();
}

for (const button of $('rankCalculatorModes').querySelectorAll('button')) {
  button.onclick = () => {
    const next = Number(button.dataset.mode);
    if (next === mode) return;
    selectMode(next);
    void fillChoices($('rankCalculatorCountrySelect').value, selectedSource()).catch(() => {});
  };
}

export const rankCalculatorOpen = () => !$('rankCalculatorModal').hidden;

export function closeRankCalculator() {
  clearResult();
  $('rankCalculatorModal').hidden = true;
}

$('rankCalculatorUseCountry').onchange = () => {
  updateDirection();
  const on = $('rankCalculatorUseCountry').checked;
  $('rankCalculatorCountryField').hidden = !on;
  $('rankCalculatorCountryHint').hidden = !on;
  $('rankCalculatorCountrySelect').required = on;
};
$('rankCalculatorSource').onchange = () => {
  const source = $('rankCalculatorSource').value;
  const isTrack = source === 'osu-track';
  const isCustom = source === 'custom-server';
  $('rankCalculatorMonth').hidden = !isTrack;
  $('rankCalculatorCustomServer').hidden = !isCustom;
  $('rankCalculatorCustomVariant').hidden = !isCustom;
  if (isTrack && !rankMonths.includes($('rankCalculatorMonth').value))
    $('rankCalculatorMonth').value = rankMonths[0] ?? '';
  if (isCustom) updateVariantOptions();
  clearResult();
};
$('rankCalculatorCustomServer').onchange = () => {
  updateVariantOptions();
  clearResult();
};
$('rankCalculatorCustomVariant').onchange = clearResult;
$('rankCalculatorMonth').onchange = clearResult;
for (const button of $('rankCalculatorDirection').querySelectorAll('button')) {
  button.onclick = () => {
    for (const other of $('rankCalculatorDirection').querySelectorAll('button'))
      other.setAttribute('aria-pressed', String(other === button));
    updateDirection();
  };
}
$('rankCalculatorRank').oninput = clearResult;
$('rankCalculatorCountrySelect').onchange = clearResult;
$('rankCalculatorPp').oninput = clearResult;
$('rankCalculatorClose').onclick = closeRankCalculator;
closeOnBackdrop($('rankCalculatorModal'), closeRankCalculator);
