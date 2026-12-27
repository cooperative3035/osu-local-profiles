/**
 * Settings -> Scores & pp -> Rank calculator: the rank a pp total has now, from the same place as
 * the profile's own rank, or had in a past month, from osu!track's updates
 * (dotnet/App/Http/RankEstimateApi.cs). With the osu! API connected, its rank in a country too.
 */
import { MODE_NAMES, countryName, fmt, monthTitle } from './format.js';
import { closeOnBackdrop } from './ui.js';
import { colourRank, rankTier } from './rank-tier.js';
import { t } from './i18n.js';

const $ = (id) => document.getElementById(id);

let mode = 0;
/** Counts the questions asked, so a late answer to an earlier one is dropped. */
let asked = 0;

/** `2014-05` as the page's language writes it, from the middle of the month in any time zone. */
const monthName = (month) => monthTitle(Date.parse(`${month}-15T12:00:00Z`));

async function ask(path, params) {
  const response = await fetch(`${path}?${new URLSearchParams(params)}`);
  if (!response.ok) throw new Error(`HTTP ${response.status}`);
  return response.json();
}

/** The months this mode has a curve for, newest first under their years, and the countries. */
async function fillChoices(country) {
  const { months, countries } = await ask('/api/rank-choices', { mode });
  const month = $('rankCalculatorMonth');
  const chosen = month.value;
  const years = Map.groupBy(months.toReversed(), (m) => m.slice(0, 4));
  month.replaceChildren(new Option(t('rankCalculator.now'), ''), ...[...years].map(([year, list]) => {
    const group = document.createElement('optgroup');
    group.label = year;
    group.append(...list.map((m) => new Option(monthName(m), m)));
    return group;
  }));
  month.value = months.includes(chosen) ? chosen : '';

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

function show(id, rank, tier, note) {
  const el = $(`rankCalculator${id}`);
  el.textContent = rank == null ? '-' : `#${fmt(rank)}`;
  colourRank(el, tier);
  $(`rankCalculator${id}Note`).textContent = note;
}

async function showGlobal(question, month) {
  let answer = null;
  try {
    answer = await ask('/api/rank-estimate', { ...question, month });
  } catch {
    /* said below */
  }
  return () => show('Global', answer?.rank, rankTier(answer?.rank, answer?.players),
    answer?.rank == null ? t('rankCalculator.unavailable')
      : answer.source === 'osu-track' ? `osu!track, ${monthName(month)}`
        : answer.source === 'osu-api' ? t('osuApi.title') : t('installSettings.globalRankDumps'));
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
  }[answer?.reason] ?? (() => t('countryRank.unavailable'));
  return () => show('Country', answer?.rank, null, answer?.rank == null ? why() : name);
}

/** `country` is the profile's own, to start from, and `place` where the osu! API is connected. */
export function openRankCalculator(currentMode, { country, place }) {
  mode = currentMode;
  clearResult();
  $('rankCalculatorMode').textContent = MODE_NAMES[mode];
  $('rankCalculatorModal').hidden = false;
  $('rankCalculatorPp').focus();
  void fillChoices(country).catch(() => {});

  $('rankCalculatorForm').onsubmit = async (event) => {
    event.preventDefault();
    clearResult();
    const question = asked;
    $('rankCalculatorCalculate').disabled = true;
    const params = { pp: $('rankCalculatorPp').value, mode };
    const inCountry = $('rankCalculatorUseCountry').checked;
    const answers = await Promise.all([
      showGlobal(params, $('rankCalculatorMonth').value),
      ...(inCountry ? [showCountry(params, $('rankCalculatorCountrySelect').value, place)] : []),
    ]);
    if (question !== asked) return;
    for (const put of answers) put();
    $('rankCalculatorCountryResult').hidden = !inCountry;
    $('rankCalculatorResult').hidden = false;
    $('rankCalculatorCalculate').disabled = false;
  };
}

export const rankCalculatorOpen = () => !$('rankCalculatorModal').hidden;

export function closeRankCalculator() {
  clearResult();
  $('rankCalculatorModal').hidden = true;
}

$('rankCalculatorUseCountry').onchange = () => {
  clearResult();
  const on = $('rankCalculatorUseCountry').checked;
  $('rankCalculatorCountryField').hidden = !on;
  $('rankCalculatorCountryHint').hidden = !on;
  $('rankCalculatorCountrySelect').required = on;
};
$('rankCalculatorMonth').onchange = clearResult;
$('rankCalculatorCountrySelect').onchange = clearResult;
$('rankCalculatorPp').oninput = clearResult;
$('rankCalculatorClose').onclick = closeRankCalculator;
closeOnBackdrop($('rankCalculatorModal'), closeRankCalculator);
