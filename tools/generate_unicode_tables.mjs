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

// Fast collector using pre-filtered assigned scalar code points (for properties guaranteed to be subset of Assigned minus surrogates)
const assignedWithSurrogatesRanges = collectRanges('\\p{Assigned}', 'u', true);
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
  'Any', 'Assigned', 'Changes_When_NFKC_Casefolded', 'Default_Ignorable_Code_Point',
  'Extended_Pictographic', 'Noncharacter_Code_Point', 'Pattern_Syntax', 'Pattern_White_Space'
]);
for (const [canon, aliases] of binaryProps) {
  let ranges;
  if (canon === 'Any') {
    ranges = [[0, MAX_CP]];
  } else if (canon === 'Assigned') {
    ranges = assignedWithSurrogatesRanges;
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
// Fetched from official Unicode 17.0 emoji-sequences.txt & emoji-zwj-sequences.txt and verified 100% against V8!
function parseEmojiSequenceFile(text, typeFilter) {
  const results = [];
  for (const rawLine of text.split(/\r?\n/)) {
    const line = rawLine.split('#')[0].trim();
    if (!line) continue;
    const parts = line.split(';').map(p => p.trim());
    if (parts.length < 2) continue;
    if (typeFilter && parts[1] !== typeFilter) continue;
    const field = parts[0];
    if (field.includes('..')) {
      const [sHex, eHex] = field.split('..');
      const s = parseInt(sHex, 16), e = parseInt(eHex, 16);
      for (let cp = s; cp <= e; cp++) results.push(String.fromCodePoint(cp));
    } else {
      const cps = field.split(/\s+/).map(h => parseInt(h, 16));
      results.push(String.fromCodePoint(...cps));
    }
  }
  return results;
}

async function collectVStringProperties() {
  const seqResp = await fetch('https://unicode.org/Public/17.0.0/emoji/emoji-sequences.txt');
  if (!seqResp.ok) throw new Error(`Failed to fetch emoji-sequences.txt: ${seqResp.status}`);
  const seqText = await seqResp.text();

  const zwjResp = await fetch('https://unicode.org/Public/17.0.0/emoji/emoji-zwj-sequences.txt');
  if (!zwjResp.ok) throw new Error(`Failed to fetch emoji-zwj-sequences.txt: ${zwjResp.status}`);
  const zwjText = await zwjResp.text();

  // Basic_Emoji: single code points + multi-cp sequences (cp + U+FE0F)
  const basicRe = /^\p{Basic_Emoji}$/v;
  const basicSingles = new Set();
  const basicMultiSet = new Set();
  for (const s of parseEmojiSequenceFile(seqText, 'Basic_Emoji')) {
    if (!basicRe.test(s)) throw new Error(`V8 rejected Basic_Emoji: ${[...s].map(c => c.codePointAt(0).toString(16)).join(' ')}`);
    const cps = [...s];
    if (cps.length === 1) basicSingles.add(cps[0].codePointAt(0));
    else basicMultiSet.add(s);
  }
  // Also scan all Emoji code points to be 100% certain no single-cp Basic_Emoji was missed
  for (let i = 0; i < assignedCps.length; i++) {
    const s = assignedStrs[i];
    if (basicRe.test(s)) basicSingles.add(assignedCps[i]);
    if (basicRe.test(s + '\uFE0F')) basicMultiSet.add(s + '\uFE0F');
  }
  const basicSingleSorted = Array.from(basicSingles).sort((a, b) => a - b);
  const basicSingleRanges = [];
  for (const cp of basicSingleSorted) {
    if (basicSingleRanges.length > 0 && basicSingleRanges[basicSingleRanges.length - 1][1] + 1 === cp) {
      basicSingleRanges[basicSingleRanges.length - 1][1] = cp;
    } else {
      basicSingleRanges.push([cp, cp]);
    }
  }
  const basicMultiStrings = Array.from(basicMultiSet).sort();

  const collectFromFile = (text, ucdType, propName) => {
    const re = new RegExp(`^\\p{${propName}}$`, 'v');
    const set = new Set();
    for (const s of parseEmojiSequenceFile(text, ucdType)) {
      if (!re.test(s)) throw new Error(`V8 rejected ${propName}: ${[...s].map(c => c.codePointAt(0).toString(16)).join(' ')}`);
      set.add(s);
    }
    return Array.from(set).sort();
  };

  const keycapStrings = collectFromFile(seqText, 'Emoji_Keycap_Sequence', 'Emoji_Keycap_Sequence');
  const modSeqStrings = collectFromFile(seqText, 'RGI_Emoji_Modifier_Sequence', 'RGI_Emoji_Modifier_Sequence');
  const flagStrings = collectFromFile(seqText, 'RGI_Emoji_Flag_Sequence', 'RGI_Emoji_Flag_Sequence');
  const tagStrings = collectFromFile(seqText, 'RGI_Emoji_Tag_Sequence', 'RGI_Emoji_Tag_Sequence');
  const zwjArr = collectFromFile(zwjText, 'RGI_Emoji_ZWJ_Sequence', 'RGI_Emoji_ZWJ_Sequence');

  const rgiSingleRanges = basicSingleRanges;
  const rgiMultiStrings = Array.from(new Set([
    ...basicMultiStrings, ...keycapStrings, ...modSeqStrings, ...flagStrings, ...tagStrings, ...zwjArr
  ])).sort();

  // Verify every single RGI_Emoji multi-string against V8
  const rgiRe = /^\p{RGI_Emoji}$/v;
  for (const s of rgiMultiStrings) {
    if (!rgiRe.test(s)) throw new Error(`V8 rejected RGI_Emoji: ${[...s].map(c => c.codePointAt(0).toString(16)).join(' ')}`);
  }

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

const vStringProps = await collectVStringProperties();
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
