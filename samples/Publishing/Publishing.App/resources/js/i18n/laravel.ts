// Ported from Laravel (laravel/framework), MIT License, Copyright (c) Taylor Otwell: Illuminate\Translation\MessageSelector and Translator::makeReplacements.
// See THIRD-PARTY-NOTICES.md.
// M14: Laravel's pluralization and placeholder rules for the client, ported from LaraNet's MessageSelector and
// Translator.Replace (themselves ports of Laravel 12's MessageSelector and makeReplacements), so that trans() and
// transChoice() in a Vue page give the text the server gives for the same key.
//
// laravel-vue-i18n 2.9.0 keeps its own copies of these two rules, and they differ from Laravel's in places that a
// page can reach: `pt_BR`-style locales, PHP's numeric comparisons in `[a,b]` conditions, PHP's float text (`3.3`, not
// `3.3000000000000003`), a null replacement (it throws), `$&` in a replacement value (String.replace patterns),
// and replacing a value that itself contains a placeholder (strtr replaces once). `patchI18n` installs these in its
// I18n class; everything else (loading, reactivity, $t/$tChoice) is the package's.
//
// This file has no imports and only erasable TypeScript, so `node --experimental-strip-types` can run it for the
// conformance test (tests/LaraNet.Tests/InertiaTranslationsM14Tests.cs).

/** A replacement value: text, a number, a bool, null, or a function that rewrites `<name>...</name>` (a tag). */
export type ReplacementValue = string | number | boolean | null | undefined | bigint | ((content: string) => string)

export type Replacements = Record<string, ReplacementValue>

// ------------------------------------------------------------------------------------------------ MessageSelector

/** Laravel's `choose`: the segment of `line` for `number` in `locale`. */
export function choose(line: string, number: number, locale: string): string {
  const segments = line.split('|')
  for (const segment of segments) {
    const value = extractFromString(segment, number)
    if (value !== null) return trimPhp(value)
  }
  const stripped = segments.map(stripCondition)
  const index = getPluralIndex(locale, number)
  if (stripped.length === 1 || index >= stripped.length || index < 0) return stripped[0]
  return stripped[index]
}

// /^\s*[\{\[]\s*([-?\d|*,\.*]*)\s*[\}\]](.*)/s
function matchCondition(part: string): { condition: string; valueStart: number } | null {
  let i = skipPcreSpace(part, 0)
  if (i >= part.length || (part[i] !== '{' && part[i] !== '[')) return null
  i = skipPcreSpace(part, i + 1)
  const start = i
  while (i < part.length && isConditionChar(part[i])) i++
  const end = i
  i = skipPcreSpace(part, i)
  if (i >= part.length || (part[i] !== '}' && part[i] !== ']')) return null
  return { condition: part.substring(start, end), valueStart: i + 1 }
}

function isConditionChar(c: string): boolean {
  return c === '-' || c === '?' || (c >= '0' && c <= '9') || c === '|' || c === '*' || c === ',' || c === '.'
}

function skipPcreSpace(s: string, i: number): number {
  while (i < s.length && ' \t\n\v\f\r'.includes(s[i])) i++
  return i
}

function extractFromString(part: string, number: number): string | null {
  const match = matchCondition(part)
  if (match === null) return null
  const value = part.substring(match.valueStart)
  const condition = match.condition
  const comma = condition.indexOf(',')
  if (comma >= 0) {
    const from = condition.substring(0, comma)
    const to = condition.substring(comma + 1)
    if (to === '*' && phpCompare(number, from) >= 0) return value
    if (from === '*' && phpCompare(number, to) <= 0) return value
    if (phpCompare(number, from) >= 0 && phpCompare(number, to) <= 0) return value
  }
  return phpCompare(number, condition) === 0 ? value : null
}

function stripCondition(part: string): string {
  const match = matchCondition(part)
  return match === null ? part : part.substring(match.valueStart)
}

/** PHP 8's `$number <=> $text`: numerically for a numeric string, otherwise as strings. */
function phpCompare(number: number, text: string): number {
  const parsed = parsePhpNumeric(text)
  if (parsed !== null) return number < parsed ? -1 : number > parsed ? 1 : 0
  const own = phpNumberText(number)
  return own < text ? -1 : own > text ? 1 : 0
}

// PHP 8 numeric strings: optional surrounding whitespace, a sign, digits with an optional fraction and exponent.
function parsePhpNumeric(text: string): number | null {
  const trimmed = text.replace(/^[ \t\n\r\v\f]+|[ \t\n\r\v\f]+$/g, '')
  return /^[+-]?(\d+(\.\d*)?|\.\d+)([eE][+-]?\d+)?$/.test(trimmed) ? Number(trimmed) : null
}

/**
 * PHP's string cast of a float (`precision` = 14 significant digits): 2.0 is "2", 1.1 + 2.2 is "3.3", 1e15 is
 * "1.0E+15", 0.00001 is "1.0E-5".
 */
export function phpNumberText(number: number): string {
  if (Number.isNaN(number)) return 'NAN'
  if (!Number.isFinite(number)) return number > 0 ? 'INF' : '-INF'
  if (number === 0) return Object.is(number, -0) ? '-0' : '0'
  const scientific = Math.abs(number).toExponential(13)
  const e = scientific.indexOf('e')
  const exponent = Number(scientific.substring(e + 1))
  const digits = (scientific[0] + scientific.substring(2, e)).replace(/0+$/, '')
  const sign = number < 0 ? '-' : ''
  if (exponent < -4 || exponent >= 14) {
    const mantissa = digits.length === 1 ? digits + '.0' : digits[0] + '.' + digits.substring(1)
    return sign + mantissa + 'E' + (exponent < 0 ? '-' : '+') + Math.abs(exponent)
  }
  if (exponent < 0) return sign + '0.' + '0'.repeat(-exponent - 1) + digits
  if (digits.length <= exponent + 1) return sign + digits + '0'.repeat(exponent + 1 - digits.length)
  return sign + digits.substring(0, exponent + 1) + '.' + digits.substring(exponent + 1)
}

function trimPhp(value: string): string {
  return value.replace(/^[ \t\n\r\0\v]+|[ \t\n\r\0\v]+$/g, '')
}

const PLURAL_RULES: Array<[string[], (n: number, i: number) => number]> = [
  ['az az_AZ bo bo_CN bo_IN dz dz_BT id id_ID ja ja_JP jv ka ka_GE km km_KH kn kn_IN ko ko_KR ms ms_MY th th_TH tr tr_CY tr_TR vi vi_VN zh zh_CN zh_HK zh_SG zh_TW'.split(' '),
    () => 0],
  ['af af_ZA bn bn_BD bn_IN bg bg_BG ca ca_AD ca_ES ca_FR ca_IT da da_DK de de_AT de_BE de_CH de_DE de_LI de_LU el el_CY el_GR en en_AG en_AU en_BW en_CA en_DK en_GB en_HK en_IE en_IN en_NG en_NZ en_PH en_SG en_US en_ZA en_ZM en_ZW eo eo_US es es_AR es_BO es_CL es_CO es_CR es_CU es_DO es_EC es_ES es_GT es_HN es_MX es_NI es_PA es_PE es_PR es_PY es_SV es_US es_UY es_VE et et_EE eu eu_ES eu_FR fa fa_IR fi fi_FI fo fo_FO fur fur_IT fy fy_DE fy_NL gl gl_ES gu gu_IN ha ha_NG he he_IL hu hu_HU is is_IS it it_CH it_IT ku ku_TR lb lb_LU ml ml_IN mn mn_MN mr mr_IN nah nb nb_NO ne ne_NP nl nl_AW nl_BE nl_NL nn nn_NO no om om_ET om_KE or or_IN pa pa_IN pa_PK pap pap_AN pap_AW pap_CW ps ps_AF pt pt_BR pt_PT so so_DJ so_ET so_KE so_SO sq sq_AL sq_MK sv sv_FI sv_SE sw sw_KE sw_TZ ta ta_IN ta_LK te te_IN tk tk_TM ur ur_IN ur_PK zu zu_ZA'.split(' '),
    (n) => (n === 1 ? 0 : 1)],
  ['am am_ET bh fil fil_PH fr fr_BE fr_CA fr_CH fr_FR fr_LU gun hi hi_IN hy hy_AM ln ln_CD mg mg_MG nso nso_ZA ti ti_ER ti_ET wa wa_BE xbr'.split(' '),
    (n) => (n === 0 || n === 1 ? 0 : 1)],
  ['be be_BY bs bs_BA hr hr_HR ru ru_RU ru_UA sr sr_ME sr_RS uk uk_UA'.split(' '),
    (_, i) => (i % 10 === 1 && i % 100 !== 11 ? 0 : i % 10 >= 2 && i % 10 <= 4 && (i % 100 < 10 || i % 100 >= 20) ? 1 : 2)],
  ['cs cs_CZ sk sk_SK'.split(' '), (n) => (n === 1 ? 0 : n >= 2 && n <= 4 ? 1 : 2)],
  ['ga ga_IE'.split(' '), (n) => (n === 1 ? 0 : n === 2 ? 1 : 2)],
  ['lt lt_LT'.split(' '), (_, i) => (i % 10 === 1 && i % 100 !== 11 ? 0 : i % 10 >= 2 && (i % 100 < 10 || i % 100 >= 20) ? 1 : 2)],
  ['sl sl_SI'.split(' '), (_, i) => (i % 100 === 1 ? 0 : i % 100 === 2 ? 1 : i % 100 === 3 || i % 100 === 4 ? 2 : 3)],
  ['mk mk_MK'.split(' '), (_, i) => (i % 10 === 1 ? 0 : 1)],
  ['mt mt_MT'.split(' '), (n, i) => (n === 1 ? 0 : n === 0 || (i % 100 > 1 && i % 100 < 11) ? 1 : i % 100 > 10 && i % 100 < 20 ? 2 : 3)],
  ['lv lv_LV'.split(' '), (n, i) => (n === 0 ? 0 : i % 10 === 1 && i % 100 !== 11 ? 1 : 2)],
  ['pl pl_PL'.split(' '), (n, i) => (n === 1 ? 0 : i % 10 >= 2 && i % 10 <= 4 && (i % 100 < 12 || i % 100 > 14) ? 1 : 2)],
  ['cy cy_GB'.split(' '), (n) => (n === 1 ? 0 : n === 2 ? 1 : n === 8 || n === 11 ? 2 : 3)],
  ['ro ro_RO'.split(' '), (n, i) => (n === 1 ? 0 : n === 0 || (i % 100 > 0 && i % 100 < 20) ? 1 : 2)],
  ['ar ar_AE ar_BH ar_DZ ar_EG ar_IN ar_IQ ar_JO ar_KW ar_LB ar_LY ar_MA ar_OM ar_QA ar_SA ar_SD ar_SS ar_SY ar_TN ar_YE'.split(' '),
    (n, i) => (n === 0 ? 0 : n === 1 ? 1 : n === 2 ? 2 : i % 100 >= 3 && i % 100 <= 10 ? 3 : i % 100 >= 11 && i % 100 <= 99 ? 4 : 5)],
]

const PLURAL_INDEX = new Map<string, (n: number, i: number) => number>()
for (const [locales, rule] of PLURAL_RULES) for (const locale of locales) PLURAL_INDEX.set(locale, rule)

/**
 * Laravel's `getPluralIndex`. Locales are matched as Laravel matches them, with an underscore: `pt_BR` has a rule,
 * `pt-BR` does not. `(int) $number` (`i`) truncates toward zero; an unknown locale has one form.
 */
export function getPluralIndex(locale: string, number: number): number {
  const rule = PLURAL_INDEX.get(locale)
  return rule === undefined ? 0 : rule(number, Math.trunc(number))
}

// ------------------------------------------------------------------------------------------------ makeReplacements

/**
 * The text of a replacement value as LaraNet's server writes it: null is empty, a bool is `true`/`false`, a whole
 * number is its digits, and any other number is PHP's float text. (JavaScript has one number type, so a whole
 * float such as `1e15` is written as an integer: `1000000000000000`, where PHP writes `1.0E+15`.)
 */
export function valueText(value: ReplacementValue): string {
  if (value === null || value === undefined) return ''
  if (typeof value === 'string') return value
  if (typeof value === 'boolean') return value ? 'true' : 'false'
  if (typeof value === 'number') return Number.isSafeInteger(value) ? String(value === 0 ? 0 : value) : phpNumberText(value)
  return String(value)
}

/**
 * Laravel's `makeReplacements`: a function value rewrites `<name>...</name>`; any other value replaces `:name`,
 * `:Name` (first letter upper-cased) and `:NAME` (upper-cased), in one pass, longest name first, as `strtr` does.
 * `countText`, when given, is one more replacement named `count` after the others (transChoice's `:count`).
 */
export function makeReplacements(line: string, replace: Replacements | null | undefined, countText?: string): string {
  const entries = Object.entries(replace ?? {})
  if ((entries.length === 0 && countText === undefined) || line.length === 0) return line
  const pairs: Array<{ name: string; text: string }> = []
  for (const [name, value] of entries) {
    if (typeof value === 'function') {
      line = replaceTags(line, name, value)
      continue
    }
    if (name.length === 0) continue
    pairs.push({ name, text: valueText(value) })
  }
  if (countText !== undefined) pairs.push({ name: 'count', text: countText })
  return pairs.length === 0 ? line : strtr(line, pairs)
}

function strtr(line: string, pairs: Array<{ name: string; text: string }>): string {
  let out = ''
  let copied = 0
  for (let i = line.indexOf(':'); i >= 0 && i < line.length; i = line.indexOf(':', i + 1)) {
    let best = -1
    let bestForm = 0
    let bestLength = 0
    for (let p = 0; p < pairs.length; p++) {
      const name = pairs[p].name
      if (name.length < bestLength) continue
      for (let form = 0; form < 3; form++) {
        const search = form === 0 ? ucFirst(name) : form === 1 ? upper(name) : name
        if (search.length === name.length && line.startsWith(search, i + 1)) {
          best = p
          bestForm = form
          bestLength = name.length
        }
      }
    }
    if (best < 0) continue
    const text = pairs[best].text
    out += line.substring(copied, i) + (bestForm === 0 ? ucFirst(text) : bestForm === 1 ? upper(text) : text)
    i += bestLength
    copied = i + 1
  }
  return copied === 0 ? line : out + line.substring(copied)
}

// preg_replace_callback('/<name>(.*?)<\/name>/', ...): '.' does not match a newline.
function replaceTags(line: string, name: string, tag: (content: string) => string): string {
  const open = `<${name}>`
  const close = `</${name}>`
  let out = ''
  let copied = 0
  let start = line.indexOf(open)
  while (start >= 0) {
    const contentStart = start + open.length
    const end = line.indexOf(close, contentStart)
    if (end < 0) break
    const content = line.substring(contentStart, end)
    if (content.includes('\n')) {
      start = line.indexOf(open, start + 1)
      continue
    }
    out += line.substring(copied, start) + tag(content)
    copied = end + close.length
    start = line.indexOf(open, copied)
  }
  return out + line.substring(copied)
}

// The server's upper-casing: each character's simple mapping (a character whose upper case is longer is kept), and
// "ß" as "SS", as mb_strtoupper writes it.
function upperChar(c: string): string {
  if (c === 'ß') return 'SS'
  const u = c.toUpperCase()
  return u.length === c.length ? u : c
}

function upper(value: string): string {
  let out = ''
  for (const c of value) out += upperChar(c)
  return out
}

// Str::ucfirst: the first character upper-cased, the rest unchanged.
function ucFirst(value: string): string {
  if (value.length === 0) return value
  const first = String.fromCodePoint(value.codePointAt(0)!)
  return upperChar(first) + value.substring(first.length)
}

// ------------------------------------------------------------------------------------------------ the package

/** The part of laravel-vue-i18n's I18n class this file replaces. */
export interface I18nLike {
  options: { lang?: string; fallbackLang?: string }
  wTrans(key: string, replacements?: Record<string, string>): { readonly value: string }
}

/** The locale whose lines a key came from (the server's `localeForChoice`); set by the LaraNet setup per locale. */
export type LocaleForChoice = (lang: string, key: string) => string

/**
 * Installs Laravel's replacement and plural rules in laravel-vue-i18n's I18n class: `makeReplacements` and
 * `wTransChoice` (used by `trans`, `wTrans`, `transChoice`, `wTransChoice`, `$t` and `$tChoice`).
 */
export function patchI18n(
  I18n: { prototype: object },
  computed: <T>(getter: () => T) => { readonly value: T },
  localeForChoice: LocaleForChoice,
): void {
  const proto = I18n.prototype as Record<string, unknown>
  if (proto.__laranet) return
  proto.__laranet = true
  proto.makeReplacements = function (message: unknown, replacements: Replacements) {
    return makeReplacements(typeof message === 'string' ? message : '', replacements)
  }
  proto.wTransChoice = function (this: I18nLike, key: string, number: number, replacements: Replacements = {}) {
    // Laravel chooses the segment from the line before replacing (a value with '|' does not split it), in the
    // locale that has the key, and fills :count with the number unless a count replacement is given.
    const line = this.wTrans(key)
    return computed(() => {
      const lang = this.options.lang || this.options.fallbackLang || 'en'
      const chosen = choose(line.value, number, localeForChoice(lang, key))
      const hasCount = replacements.count !== undefined && replacements.count !== null
      return makeReplacements(chosen, replacements, hasCount ? undefined : valueText(number))
    })
  }
}
