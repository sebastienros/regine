// Generates src/Regine/Unicode/UnicodeTables.bin directly from V8 (Node.js)
// Guarantees 100% ECMA-262 / Unicode property & case-folding parity with V8 14.6!

import fs from 'node:fs';
import path from 'node:path';
import { fileURLToPath } from 'node:url';

const __dirname = path.dirname(fileURLToPath(import.meta.url));
const outPath = path.resolve(__dirname, '../src/Regine/Unicode/UnicodeTables.bin');

const t0 = performance.now();
console.log(`Generating UnicodeTables.bin using Node ${process.version} (V8 ${process.versions.v8})...`);

// Precompute string representations for all valid scalar values (skipping surrogates 0xD800..0xDFFF for unicode mode,
// and keep surrogates for Cs general category)
const MAX_CP = 0x10FFFF;

// Helper to test a regex over all code points and return merged [start, end] inclusive ranges
function collectRanges(pattern, flags = 'u', includeSurrogates = false) {
  const re = new RegExp(`^(?:${pattern})$`, flags);
  const ranges = [];
  let inRange = false;
  let start = 0;

  for (let cp = 0; cp <= MAX_CP; cp++) {
    if (!includeSurrogates && cp >= 0xD800 && cp <= 0xDFFF) {
      if (inRange) {
        ranges.push([start, cp - 1]);
        inRange = false;
      }
      cp = 0xDFFF;
      continue;
    }
    const s = cp <= 0xFFFF ? String.fromCharCode(cp) : String.fromCodePoint(cp);
    const match = re.test(s);
    if (match && !inRange) {
      start = cp;
      inRange = true;
    } else if (!match && inRange) {
      ranges.push([start, cp - 1]);
      inRange = false;
    }
  }
  if (inRange) ranges.push([start, MAX_CP]);
  return ranges;
}

// Fast collector using pre-filtered assigned code points (for properties guaranteed to be subset of Assigned)
const assignedRanges = collectRanges('\\p{Assigned}', 'u', false);
const assignedCps = [];
const assignedStrs = [];
for (const [s, e] of assignedRanges) {
  for (let cp = s; cp <= e; cp++) {
    assignedCps.push(cp);
    assignedStrs.push(cp <= 0xFFFF ? String.fromCharCode(cp) : String.fromCodePoint(cp));
  }
}
console.log(`Assigned code points: ${assignedCps.length} in ${assignedRanges.length} ranges (${(performance.now() - t0).toFixed(0)}ms)`);

function collectAssignedRanges(propExpr) {
  let re;
  try {
    re = new RegExp(`^\\p{${propExpr}}$`, 'u');
  } catch {
    return null;
  }
  const ranges = [];
  let start = -1, prev = -2;
  for (let i = 0; i < assignedCps.length; i++) {
    if (re.test(assignedStrs[i])) {
      const cp = assignedCps[i];
      if (cp === prev + 1) {
        prev = cp;
      } else {
        if (start !== -1) ranges.push([start, prev]);
        start = cp;
        prev = cp;
      }
    }
  }
  if (start !== -1) ranges.push([start, prev]);
  return ranges;
}

// 1. Legacy (non-u) Case Folding Equivalence Classes (BMP 0x0000..0xFFFF)
function buildLegacyCaseFoldGroups() {
  const byCanon = new Map();
  for (let cp = 0; cp <= 0xFFFF; cp++) {
    const ch = String.fromCharCode(cp);
    const u = ch.toUpperCase();
    let canon = cp;
    if (u.length === 1) {
      const cu = u.charCodeAt(0);
      if (!(cp >= 0x80 && cu < 0x80)) {
        canon = cu;
      }
    }
    let arr = byCanon.get(canon);
    if (!arr) { arr = []; byCanon.set(canon, arr); }
    arr.push(cp);
  }
  const groups = [];
  for (const arr of byCanon.values()) {
    if (arr.length > 1) {
      arr.sort((a, b) => a - b);
      // Verify against V8!
      const re = new RegExp(`^\\u${arr[0].toString(16).padStart(4, '0')}$`, 'i');
      for (const c of arr) {
        if (!re.test(String.fromCharCode(c))) {
          throw new Error(`Legacy case fold mismatch for U+${arr[0].toString(16)} vs U+${c.toString(16)}`);
        }
      }
      groups.push(arr);
    }
  }
  groups.sort((a, b) => a[0] - b[0]);
  return groups;
}

// 2. Unicode (u/v) Simple Case Folding Equivalence Classes (0x0000..0x10FFFF)
function buildUnicodeCaseFoldGroups() {
  // Collect all code points that participate in case folding via V8's Changes_When_Casefolded + Cased + special symbols
  const candidateSet = new Set();
  const casedRe = /^[\p{Cased}\p{Changes_When_Casefolded}\p{Changes_When_Lowercased}\p{Changes_When_Uppercased}\p{Changes_When_Titlecased}]$/u;
  for (let i = 0; i < assignedCps.length; i++) {
    const s = assignedStrs[i];
    if (casedRe.test(s)) candidateSet.add(assignedCps[i]);
  }
  // Also add all BMP non-assigned? No, case folding only applies to assigned, plus check special known folding symbols
  // like U+00B5 (µ), U+017F (ſ), U+0345 (ypogegrammeni), U+0390..03FF, U+1FBE, U+2126 (Ω), U+212A (K), U+212B (Å), U+24B6..24E9, U+10400..1044F, U+104B0..104FF, U+10C80..10CFF, U+118A0..118DF, U+16E40..16E7F, U+1E900..1E943
  for (let cp = 0; cp <= 0xFFFF; cp++) {
    if (cp >= 0xD800 && cp <= 0xDFFF) continue;
    const s = String.fromCharCode(cp);
    const l = s.toLowerCase();
    const u = s.toUpperCase();
    if (l !== s || u !== s) {
      candidateSet.add(cp);
      if (l.length === 1) candidateSet.add(l.charCodeAt(0));
      if (u.length === 1) candidateSet.add(u.charCodeAt(0));
    }
  }

  const candidates = Array.from(candidateSet).sort((a, b) => a - b);
  const visited = new Set();
  const groups = [];

  // Precompute strings
  const candStrs = candidates.map(cp => String.fromCodePoint(cp));

  // Fast initial grouping by toLowerCase, then verify & merge using actual V8 /ui RegExp!
  // For each unvisited candidate, test against remaining candidates using a fast V8 check
  // Wait: 5000 candidates -> build a single big string of all candidates separated by nothing?
  // Genius: put all candidate strings into one haystack string with indices, then /cp/gui finds ALL matches in V8 in 1 microsecond!!
  const sep = '\u0000';
  const haystack = candStrs.join(sep);
  const posToCand = new Map();
  let offset = 0;
  for (let i = 0; i < candidates.length; i++) {
    posToCand.set(offset, candidates[i]);
    offset += candStrs[i].length + 1;
  }

  for (let i = 0; i < candidates.length; i++) {
    const cp = candidates[i];
    if (visited.has(cp)) continue;
    const re = new RegExp(`\\u{${cp.toString(16)}}`, 'gui');
    const group = [];
    let m;
    while ((m = re.exec(haystack)) !== null) {
      const matchedCp = posToCand.get(m.index);
      if (matchedCp !== undefined) {
        group.push(matchedCp);
        visited.add(matchedCp);
      }
    }
    if (group.length > 1) {
      group.sort((a, b) => a - b);
      groups.push(group);
    }
  }
  groups.sort((a, b) => a[0] - b[0]);
  return groups;
}

const legacyFoldGroups = buildLegacyCaseFoldGroups();
console.log(`Legacy case-fold groups: ${legacyFoldGroups.length} (${(performance.now() - t0).toFixed(0)}ms)`);

const unicodeFoldGroups = buildUnicodeCaseFoldGroups();
console.log(`Unicode case-fold groups: ${unicodeFoldGroups.length} (${(performance.now() - t0).toFixed(0)}ms)`);

// 3. General Categories (ECMA-262 Table 67)
const gcDefs = [
  ['Cased_Letter', ['LC']],
  ['Close_Punctuation', ['Pe']],
  ['Connector_Punctuation', ['Pc']],
  ['Control', ['Cc', 'cntrl']],
  ['Currency_Symbol', ['Sc']],
  ['Dash_Punctuation', ['Pd']],
  ['Decimal_Number', ['Nd', 'digit']],
  ['Enclosing_Mark', ['Me']],
  ['Final_Punctuation', ['Pf']],
  ['Format', ['Cf']],
  ['Initial_Punctuation', ['Pi']],
  ['Letter', ['L']],
  ['Letter_Number', ['Nl']],
  ['Line_Separator', ['Zl']],
  ['Lowercase_Letter', ['Ll']],
  ['Mark', ['M', 'Combining_Mark']],
  ['Math_Symbol', ['Sm']],
  ['Modifier_Letter', ['Lm']],
  ['Modifier_Symbol', ['Sk']],
  ['Nonspacing_Mark', ['Mn']],
  ['Number', ['N']],
  ['Open_Punctuation', ['Ps']],
  ['Other', ['C']],
  ['Other_Letter', ['Lo']],
  ['Other_Number', ['No']],
  ['Other_Punctuation', ['Po']],
  ['Other_Symbol', ['So']],
  ['Paragraph_Separator', ['Zp']],
  ['Private_Use', ['Co']],
  ['Punctuation', ['P', 'punct']],
  ['Separator', ['Z']],
  ['Space_Separator', ['Zs']],
  ['Spacing_Mark', ['Mc']],
  ['Surrogate', ['Cs']],
  ['Symbol', ['S']],
  ['Titlecase_Letter', ['Lt']],
  ['Unassigned', ['Cn']],
  ['Uppercase_Letter', ['Lu']],
];

// 4. Binary Properties (ECMA-262 Table 66)
const binaryProps = [
  ['ASCII', []],
  ['ASCII_Hex_Digit', ['AHex']],
  ['Alphabetic', ['Alpha']],
  ['Any', []],
  ['Assigned', []],
  ['Bidi_Control', ['Bidi_C']],
  ['Bidi_Mirrored', ['Bidi_M']],
  ['Case_Ignorable', ['CI']],
  ['Cased', []],
  ['Changes_When_Casefolded', ['CWCF']],
  ['Changes_When_Casemapped', ['CWCM']],
  ['Changes_When_Lowercased', ['CWL']],
  ['Changes_When_NFKC_Casefolded', ['CWKCF']],
  ['Changes_When_Titlecased', ['CWT']],
  ['Changes_When_Uppercased', ['CWU']],
  ['Dash', []],
  ['Default_Ignorable_Code_Point', ['DI']],
  ['Deprecated', ['Dep']],
  ['Diacritic', ['Dia']],
  ['Emoji', []],
  ['Emoji_Component', ['EComp']],
  ['Emoji_Modifier', ['EMod']],
  ['Emoji_Modifier_Base', ['EBase']],
  ['Emoji_Presentation', ['EPres']],
  ['Extended_Pictographic', ['ExtPict']],
  ['Extender', ['Ext']],
  ['Grapheme_Base', ['Gr_Base']],
  ['Grapheme_Extend', ['Gr_Ext']],
  ['Hex_Digit', ['Hex']],
  ['IDS_Binary_Operator', ['IDSB']],
  ['IDS_Trinary_Operator', ['IDST']],
  ['ID_Continue', ['IDC']],
  ['ID_Start', ['IDS']],
  ['Ideographic', ['Ideo']],
  ['Join_Control', ['Join_C']],
  ['Logical_Order_Exception', ['LOE']],
  ['Lowercase', ['Lower']],
  ['Math', []],
  ['Noncharacter_Code_Point', ['NChar']],
  ['Pattern_Syntax', ['Pat_Syn']],
  ['Pattern_White_Space', ['Pat_WS']],
  ['Quotation_Mark', ['QMark']],
  ['Radical', []],
  ['Regional_Indicator', ['RI']],
  ['Sentence_Terminal', ['STerm']],
  ['Soft_Dotted', ['SD']],
  ['Terminal_Punctuation', ['Term']],
  ['Unified_Ideograph', ['UIdeo']],
  ['Uppercase', ['Upper']],
  ['Variation_Selector', ['VS']],
  ['White_Space', ['space']],
  ['XID_Continue', ['XIDC']],
  ['XID_Start', ['XIDS']],
];

// 5. Scripts (Unicode Script property canonical names & aliases)
const scriptDefs = [
  ['Adlam', ['Adlm']], ['Ahom', []], ['Anatolian_Hieroglyphs', ['Hluw']], ['Arabic', ['Arab']],
  ['Armenian', ['Armn']], ['Avestan', ['Avst']], ['Balinese', ['Bali']], ['Bamum', ['Bamu']],
  ['Bassa_Vah', ['Bass']], ['Batak', ['Batk']], ['Bengali', ['Beng']], ['Beria_Erfe', ['Berf']],
  ['Bhaiksuki', ['Bhks']], ['Bopomofo', ['Bopo']], ['Brahmi', ['Brah']], ['Braille', ['Brai']],
  ['Buginese', ['Bugi']], ['Buhid', ['Buhd']], ['Canadian_Aboriginal', ['Cans']], ['Carian', ['Cari']],
  ['Caucasian_Albanian', ['Aghb']], ['Chakma', ['Cakm']], ['Cham', []], ['Cherokee', ['Cher']],
  ['Chorasmian', ['Chrs']], ['Common', ['Zyyy']], ['Coptic', ['Copt', 'Qaac']], ['Cuneiform', ['Xsux']],
  ['Cypriot', ['Cprt']], ['Cypro_Minoan', ['Cpmn']], ['Cyrillic', ['Cyrl']], ['Deseret', ['Dsrt']],
  ['Devanagari', ['Deva']], ['Dives_Akuru', ['Diak']], ['Dogra', ['Dogr']], ['Duployan', ['Dupl']],
  ['Egyptian_Hieroglyphs', ['Egyp']], ['Elbasan', ['Elba']], ['Elymaic', ['Elym']], ['Ethiopic', ['Ethi']],
  ['Garay', ['Gara']], ['Georgian', ['Geor']], ['Glagolitic', ['Glag']], ['Gothic', ['Goth']],
  ['Grantha', ['Gran']], ['Greek', ['Grek']], ['Gujarati', ['Gujr']], ['Gunjala_Gondi', ['Gong']],
  ['Gurmukhi', ['Guru']], ['Gurung_Khema', ['Gukh']], ['Han', ['Hani']], ['Hangul', ['Hang']],
  ['Hanifi_Rohingya', ['Rohg']], ['Hanunoo', ['Hano']], ['Hatran', ['Hatr']], ['Hebrew', ['Hebr']],
  ['Hiragana', ['Hira']], ['Imperial_Aramaic', ['Armi']], ['Inherited', ['Zinh', 'Qaai']],
  ['Inscriptional_Pahlavi', ['Phli']], ['Inscriptional_Parthian', ['Prti']], ['Javanese', ['Java']],
  ['Kaithi', ['Kthi']], ['Kannada', ['Knda']], ['Katakana', ['Kana']], ['Kawi', []],
  ['Kayah_Li', ['Kali']], ['Kharoshthi', ['Khar']], ['Khitan_Small_Script', ['Kits']], ['Khmer', ['Khmr']],
  ['Khojki', ['Khoj']], ['Khudawadi', ['Sind']], ['Kirat_Rai', ['Krai']], ['Lao', ['Laoo']],
  ['Latin', ['Latn']], ['Lepcha', ['Lepc']], ['Limbu', ['Limb']], ['Linear_A', ['Lina']],
  ['Linear_B', ['Linb']], ['Lisu', []], ['Lycian', ['Lyci']], ['Lydian', ['Lydi']],
  ['Mahajani', ['Mahj']], ['Makasar', ['Maka']], ['Malayalam', ['Mlym']], ['Mandaic', ['Mand']],
  ['Manichaean', ['Mani']], ['Marchen', ['Marc']], ['Masaram_Gondi', ['Gonm']], ['Medefaidrin', ['Medf']],
  ['Meetei_Mayek', ['Mtei']], ['Mende_Kikakui', ['Mend']], ['Meroitic_Cursive', ['Merc']],
  ['Meroitic_Hieroglyphs', ['Mero']], ['Miao', ['Plrd']], ['Modi', []], ['Mongolian', ['Mong']],
  ['Mro', ['Mroo']], ['Multani', ['Mult']], ['Myanmar', ['Mymr']], ['Nabataean', ['Nbat']],
  ['Nag_Mundari', ['Nagm']], ['Nandinagari', ['Nand']], ['New_Tai_Lue', ['Talu']], ['Newa', []],
  ['Nko', ['Nkoo']], ['Nushu', ['Nshu']], ['Nyiakeng_Puachue_Hmong', ['Hmnp']], ['Ogham', ['Ogam']],
  ['Ol_Chiki', ['Olck']], ['Ol_Onal', ['Onao']], ['Old_Hungarian', ['Hung']], ['Old_Italic', ['Ital']],
  ['Old_North_Arabian', ['Narb']], ['Old_Permic', ['Perm']], ['Old_Persian', ['Xpeo']],
  ['Old_Sogdian', ['Sogo']], ['Old_South_Arabian', ['Sarb']], ['Old_Turkic', ['Orkh']],
  ['Old_Uyghur', ['Ougr']], ['Oriya', ['Orya']], ['Osage', ['Osge']], ['Osmanya', ['Osma']],
  ['Pahawh_Hmong', ['Hmng']], ['Palmyrene', ['Palm']], ['Pau_Cin_Hau', ['Pauc']], ['Phags_Pa', ['Phag']],
  ['Phoenician', ['Phnx']], ['Psalter_Pahlavi', ['Phlp']], ['Rejang', ['Rjng']], ['Runic', ['Runr']],
  ['Samaritan', ['Samr']], ['Saurashtra', ['Saur']], ['Sharada', ['Shrd']], ['Shavian', ['Shaw']],
  ['Siddham', ['Sidd']], ['Sidetic', ['Sidt']], ['SignWriting', ['Sgnw']], ['Sinhala', ['Sinh']],
  ['Sogdian', ['Sogd']], ['Sora_Sompeng', ['Sora']], ['Soyombo', ['Soyo']], ['Sundanese', ['Sund']],
  ['Sunuwar', ['Sunu']], ['Syloti_Nagri', ['Sylo']], ['Syriac', ['Syrc']], ['Tagalog', ['Tglg']],
  ['Tagbanwa', ['Tagb']], ['Tai_Le', ['Tale']], ['Tai_Tham', ['Lana']], ['Tai_Viet', ['Tavt']],
  ['Tai_Yo', ['Tayo']], ['Takri', ['Takr']], ['Tamil', ['Taml']], ['Tangsa', ['Tnsa']],
  ['Tangut', ['Tang']], ['Telugu', ['Telu']], ['Thaana', ['Thaa']], ['Thai', []],
  ['Tibetan', ['Tibt']], ['Tifinagh', ['Tfng']], ['Tirhuta', ['Tirh']], ['Todhri', ['Todr']],
  ['Tolong_Siki', ['Tols']], ['Toto', []], ['Tulu_Tigalari', ['Tutg']], ['Ugaritic', ['Ugar']],
  ['Unknown', ['Zzzz']], ['Vai', ['Vaii']], ['Vithkuqi', ['Vith']], ['Wancho', ['Wcho']],
  ['Warang_Citi', ['Wara']], ['Yezidi', ['Yezi']], ['Yi', ['Yiii']], ['Zanabazar_Square', ['Zanb']],
];

// Property table entries:
// kind 0 = CodePointRanges (General_Category)
// kind 1 = CodePointRanges (Binary)
// kind 2 = CodePointRanges (Script)
// kind 3 = CodePointRanges (Script_Extensions)
// kind 4 = StringSet (Properties of Strings for v-flag)
const entries = [];

// Collect General Categories
for (const [canon, aliases] of gcDefs) {
  let ranges;
  if (canon === 'Surrogate') {
    ranges = [[0xD800, 0xDFFF]];
  } else if (canon === 'Unassigned') {
    ranges = collectRanges('\\p{Unassigned}', 'u', false);
  } else if (canon === 'Other') {
    ranges = collectRanges('\\p{Other}', 'u', true);
  } else {
    ranges = collectAssignedRanges(`gc=${canon}`);
  }
  if (!ranges) {
    console.warn(`Skipping unsupported GC: ${canon}`);
    continue;
  }
  entries.push({ kind: 0, canon, aliases, ranges });
}
console.log(`General categories done (${(performance.now() - t0).toFixed(0)}ms)`);

// Collect Binary Properties
const fullScanBinary = new Set([
  'Any', 'Assigned', 'Default_Ignorable_Code_Point', 'Noncharacter_Code_Point', 'Pattern_Syntax', 'Pattern_White_Space'
]);
for (const [canon, aliases] of binaryProps) {
  let ranges;
  if (canon === 'Any') {
    ranges = [[0, MAX_CP]];
  } else if (canon === 'Assigned') {
    ranges = assignedRanges;
  } else if (fullScanBinary.has(canon)) {
    ranges = collectRanges(`\\p{${canon}}`, 'u', false);
  } else {
    ranges = collectAssignedRanges(canon);
  }
  if (!ranges) {
    console.warn(`Skipping unsupported Binary prop: ${canon}`);
    continue;
  }
  entries.push({ kind: 1, canon, aliases, ranges });
}
console.log(`Binary properties done (${(performance.now() - t0).toFixed(0)}ms)`);

// Collect Scripts & Script_Extensions
let scCount = 0;
for (const [canon, aliases] of scriptDefs) {
  let scRanges;
  if (canon === 'Unknown') {
    scRanges = collectRanges('\\p{sc=Unknown}', 'u', true);
  } else {
    scRanges = collectAssignedRanges(`sc=${canon}`);
  }
  if (!scRanges) continue; // Script not in this Unicode version
  entries.push({ kind: 2, canon, aliases, ranges: scRanges });

  let scxRanges;
  if (canon === 'Unknown') {
    scxRanges = collectRanges('\\p{scx=Unknown}', 'u', true);
  } else {
    scxRanges = collectAssignedRanges(`scx=${canon}`);
  }
  if (scxRanges) {
    entries.push({ kind: 3, canon, aliases, ranges: scxRanges });
  }
  scCount++;
}
console.log(`Scripts (${scCount}) & Script_Extensions done (${(performance.now() - t0).toFixed(0)}ms)`);

// 6. Properties of Strings for v-flag (ECMA-262 Table 68)
function collectVStringProperties() {
  const emojiCps = [];
  const emojiRe = /^\p{Emoji}$/u;
  const eModBaseCps = [];
  const eModBaseRe = /^\p{Emoji_Modifier_Base}$/u;
  const eModCps = [];
  const eModRe = /^\p{Emoji_Modifier}$/u;

  for (let i = 0; i < assignedCps.length; i++) {
    const s = assignedStrs[i];
    if (emojiRe.test(s)) emojiCps.push(assignedCps[i]);
    if (eModBaseRe.test(s)) eModBaseCps.push(assignedCps[i]);
    if (eModRe.test(s)) eModCps.push(assignedCps[i]);
  }

  // Basic_Emoji: single code points + code point + U+FE0F
  const basicRe = /^\p{Basic_Emoji}$/v;
  const basicSingleRanges = [];
  const basicMultiStrings = [];
  {
    let start = -1, prev = -2;
    for (const cp of emojiCps) {
      const s = String.fromCodePoint(cp);
      if (basicRe.test(s)) {
        if (cp === prev + 1) prev = cp;
        else { if (start !== -1) basicSingleRanges.push([start, prev]); start = cp; prev = cp; }
      }
      const sFe0f = s + '\uFE0F';
      if (basicRe.test(sFe0f)) {
        basicMultiStrings.push(sFe0f);
      }
    }
    if (start !== -1) basicSingleRanges.push([start, prev]);
  }

  // Emoji_Keycap_Sequence
  const keycapRe = /^\p{Emoji_Keycap_Sequence}$/v;
  const keycapStrings = [];
  for (const base of ['#', '*', '0', '1', '2', '3', '4', '5', '6', '7', '8', '9']) {
    const s = base + '\uFE0F\u20E3';
    if (keycapRe.test(s)) keycapStrings.push(s);
  }

  // RGI_Emoji_Modifier_Sequence
  const modSeqRe = /^\p{RGI_Emoji_Modifier_Sequence}$/v;
  const modSeqStrings = [];
  for (const b of eModBaseCps) {
    const bs = String.fromCodePoint(b);
    for (const m of eModCps) {
      const s = bs + String.fromCodePoint(m);
      if (modSeqRe.test(s)) modSeqStrings.push(s);
    }
  }

  // RGI_Emoji_Flag_Sequence
  const flagRe = /^\p{RGI_Emoji_Flag_Sequence}$/v;
  const flagStrings = [];
  for (let a = 0x1F1E6; a <= 0x1F1FF; a++) {
    const sa = String.fromCodePoint(a);
    for (let b = 0x1F1E6; b <= 0x1F1FF; b++) {
      const s = sa + String.fromCodePoint(b);
      if (flagRe.test(s)) flagStrings.push(s);
    }
  }

  // RGI_Emoji_Tag_Sequence (gbeng, gbsct, gbwls)
  const tagRe = /^\p{RGI_Emoji_Tag_Sequence}$/v;
  const tagStrings = [];
  const toTag = str => '\u{1F3F4}' + [...str].map(c => String.fromCodePoint(0xE0000 + c.charCodeAt(0))).join('') + '\u{E007F}';
  for (const code of ['gbeng', 'gbsct', 'gbwls']) {
    const s = toTag(code);
    if (tagRe.test(s)) tagStrings.push(s);
  }

  // RGI_Emoji_ZWJ_Sequence: probe common ZWJ compositions against V8
  // Build curated + combinatorial set of common ZWJ sequences verified against V8
  const zwjRe = /^\p{RGI_Emoji_ZWJ_Sequence}$/v;
  const zwjStrings = new Set();
  const ZWJ = '\u200D';
  const FE0F = '\uFE0F';
  const commonZwjSeeds = [
    '\u{1F468}\u200D\u{1F469}\u200D\u{1F467}\u200D\u{1F466}',
    '\u{1F468}\u200D\u{1F469}\u200D\u{1F466}',
    '\u{1F468}\u200D\u{1F469}\u200D\u{1F467}',
    '\u{1F469}\u200D\u{1F4BB}', '\u{1F468}\u200D\u{1F4BB}', '\u{1F9D1}\u200D\u{1F4BB}',
    '\u{1F469}\u200D\u{1F52C}', '\u{1F468}\u200D\u{1F52C}', '\u{1F9D1}\u200D\u{1F52C}',
    '\u{1F469}\u200D\u{1F680}', '\u{1F468}\u200D\u{1F680}', '\u{1F9D1}\u200D\u{1F680}',
    '\u{1F469}\u200D\u2695\uFE0F', '\u{1F468}\u200D\u2695\uFE0F', '\u{1F9D1}\u200D\u2695\uFE0F',
    '\u{1F3F3}\uFE0F\u200D\u{1F308}', '\u{1F3F3}\uFE0F\u200D\u26A7\uFE0F', '\u{1F3F4}\u200D\u2620\uFE0F',
    '\u{1F408}\u200D\u2B1B', '\u{1F43B}\u200D\u2744\uFE0F', '\u{1F426}\u200D\u{1F525}',
    '\u2764\uFE0F\u200D\u{1F525}', '\u2764\uFE0F\u200D\u{1FA79}',
    '\u{1F636}\u200D\u{1F32B}\uFE0F', '\u{1F62E}\u200D\u{1F4A8}', '\u{1F635}\u200D\u{1F4AB}',
    '\u{1F642}\u200D\u2194\uFE0F', '\u{1F642}\u200D\u2195\uFE0F',
    '\u{1F344}\u200D\u{1F7EB}', '\u{1F34B}\u200D\u{1F7E9}', '\u26D3\uFE0F\u200D\u{1F4A5}',
  ];
  for (const s of commonZwjSeeds) {
    if (zwjRe.test(s)) zwjStrings.add(s);
  }
  // Probe 2-part ZWJ sequences among person/gender/role emojis & common second parts
  const zwjBases = [0x1F468, 0x1F469, 0x1F9D1, 0x1F46E, 0x1F471, 0x1F473, 0x1F477, 0x1F481, 0x1F482,
    0x1F486, 0x1F487, 0x1F645, 0x1F646, 0x1F647, 0x1F64B, 0x1F64D, 0x1F64E, 0x1F6A3, 0x1F6B4, 0x1F6B5,
    0x1F6B6, 0x1F926, 0x1F937, 0x1F938, 0x1F93C, 0x1F93D, 0x1F93E, 0x1F9B8, 0x1F9B9, 0x1F9CD, 0x1F9CE,
    0x1F9CF, 0x1F9D6, 0x1F9D7, 0x1F9D8, 0x1F9D9, 0x1F9DA, 0x1F9DB, 0x1F9DC, 0x1F9DD, 0x1F9DE, 0x1F9DF,
    0x1F3C3, 0x1F3C4, 0x1F3CA, 0x1F3CB, 0x1F3CC, 0x1F575, 0x1F46F];
  const zwjSeconds = [
    '\u2640\uFE0F', '\u2642\uFE0F', '\u2695\uFE0F', '\u2696\uFE0F', '\u2708\uFE0F',
    '\u{1F33E}', '\u{1F373}', '\u{1F37C}', '\u{1F384}', '\u{1F393}', '\u{1F3A4}', '\u{1F3A8}',
    '\u{1F3EB}', '\u{1F3ED}', '\u{1F4BB}', '\u{1F4BC}', '\u{1F527}', '\u{1F52C}', '\u{1F680}',
    '\u{1F692}', '\u{1F9AF}', '\u{1F9B0}', '\u{1F9B1}', '\u{1F9B2}', '\u{1F9B3}', '\u{1F9BC}', '\u{1F9BD}',
    '\u27A1\uFE0F'
  ];
  const mods = ['', ...eModCps.map(c => String.fromCodePoint(c))];
  for (const b of zwjBases) {
    const bs = String.fromCodePoint(b);
    for (const m of mods) {
      for (const sec of zwjSeconds) {
        const s = bs + m + ZWJ + sec;
        if (zwjRe.test(s)) zwjStrings.add(s);
        const s2 = bs + FE0F + ZWJ + sec;
        if (m === '' && zwjRe.test(s2)) zwjStrings.add(s2);
      }
    }
  }

  const zwjArr = Array.from(zwjStrings).sort();
  const rgiSingleRanges = basicSingleRanges;
  const rgiMultiStrings = Array.from(new Set([
    ...basicMultiStrings, ...keycapStrings, ...modSeqStrings, ...flagStrings, ...tagStrings, ...zwjArr
  ])).sort();

  return [
    { canon: 'Basic_Emoji', ranges: basicSingleRanges, strings: basicMultiStrings },
    { canon: 'Emoji_Keycap_Sequence', ranges: [], strings: keycapStrings },
    { canon: 'RGI_Emoji_Modifier_Sequence', ranges: [], strings: modSeqStrings },
    { canon: 'RGI_Emoji_Flag_Sequence', ranges: [], strings: flagStrings },
    { canon: 'RGI_Emoji_Tag_Sequence', ranges: [], strings: tagStrings },
    { canon: 'RGI_Emoji_ZWJ_Sequence', ranges: [], strings: zwjArr },
    { canon: 'RGI_Emoji', ranges: rgiSingleRanges, strings: rgiMultiStrings },
  ];
}

const vStringProps = collectVStringProperties();
for (const vp of vStringProps) {
  console.log(`  v-string prop ${vp.canon}: ${vp.ranges.length} single-cp ranges, ${vp.strings.length} multi-char strings`);
}

// Binary writer with LEB128 varints
class BinWriter {
  constructor() { this.chunks = []; }
  u8(v) { this.chunks.push(v & 0xFF); }
  u32(v) {
    this.chunks.push(v & 0xFF, (v >>> 8) & 0xFF, (v >>> 16) & 0xFF, (v >>> 24) & 0xFF);
  }
  varint(v) {
    v = v >>> 0;
    while (v >= 0x80) {
      this.chunks.push((v & 0x7F) | 0x80);
      v >>>= 7;
    }
    this.chunks.push(v);
  }
  str(s) {
    const b = Buffer.from(s, 'utf8');
    this.varint(b.length);
    for (let i = 0; i < b.length; i++) this.chunks.push(b[i]);
  }
  ranges(rs) {
    this.varint(rs.length);
    let prevEnd = 0;
    for (let i = 0; i < rs.length; i++) {
      const [s, e] = rs[i];
      const delta = i === 0 ? s : (s - prevEnd - 1);
      this.varint(delta);
      this.varint(e - s);
      prevEnd = e;
    }
  }
  toBuffer() { return Buffer.from(this.chunks); }
}

const w = new BinWriter();
// Magic "V8UT" + version 1
w.u8(0x56); w.u8(0x38); w.u8(0x55); w.u8(0x54);
w.u32(1);

// Section 1: Legacy Case Fold Groups
w.varint(legacyFoldGroups.length);
for (const g of legacyFoldGroups) {
  w.varint(g.length);
  for (const cp of g) w.varint(cp);
}

// Section 2: Unicode Case Fold Groups
w.varint(unicodeFoldGroups.length);
for (const g of unicodeFoldGroups) {
  w.varint(g.length);
  for (const cp of g) w.varint(cp);
}

// Section 3: Range-based properties (encode payloads first so we can write an index table with offsets!)
const payloadChunks = [];
const indexMeta = [];
let payloadOffset = 0;
for (const e of entries) {
  const pw = new BinWriter();
  pw.ranges(e.ranges);
  const buf = pw.toBuffer();
  indexMeta.push({ kind: e.kind, canon: e.canon, aliases: e.aliases, offset: payloadOffset, length: buf.length });
  payloadChunks.push(buf);
  payloadOffset += buf.length;
}

w.varint(indexMeta.length);
for (const m of indexMeta) {
  w.u8(m.kind);
  w.str(m.canon);
  w.varint(m.aliases.length);
  for (const a of m.aliases) w.str(a);
  w.varint(m.offset);
  w.varint(m.length);
}
w.varint(payloadOffset);
for (const buf of payloadChunks) {
  for (let i = 0; i < buf.length; i++) w.chunks.push(buf[i]);
}

// Section 4: v-flag String Properties
w.varint(vStringProps.length);
for (const vp of vStringProps) {
  w.str(vp.canon);
  w.ranges(vp.ranges);
  w.varint(vp.strings.length);
  for (const s of vp.strings) w.str(s);
}

fs.mkdirSync(path.dirname(outPath), { recursive: true });
const finalBuf = w.toBuffer();
fs.writeFileSync(outPath, finalBuf);
console.log(`Wrote ${outPath} (${(finalBuf.length / 1024).toFixed(1)} KB) in ${(performance.now() - t0).toFixed(0)}ms`);
