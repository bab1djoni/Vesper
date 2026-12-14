import test from 'node:test';
import assert from 'node:assert/strict';
import {queryOf, releases, selectFile} from './catalog.mjs';

const movie = {title:'Круг', original:'Circle', year:2022, season:0, episode:0, chiq:true};
const series = {...movie, season:1, episode:3};
const language = ' | Русский дубляж';
const item = (title, i) => ({Title:title, InfoHash:i.toString(16).padStart(40, 'a')});
function list(titles, query = movie) {
  return releases(query, [['rutor', titles.map(item)]], 'test-token');
}

test('rejects invalid and incomplete season/episode queries', () => {
  for (const body of [null, {}, {...series, season:0}, {...movie, year:'2022'},
    {...series, episode:-1}, {...movie, title:'/'}, {...series, episode:0}]) {
    assert.throws(() => queryOf(body), {status:400});
  }
  assert.deepEqual(queryOf(movie), movie);
});

test('rejects subtitles, unconfirmed audio, title collisions, other years and series', () => {
  const unrelated = ['Круг 2 (2022)', 'Круглый (2022)', 'Круг (2021)', 'Круг',
    'Круг S01E03 (2022)', 'Круг (Сезон 1) (2022)', 'Круг (2021) [релиз 2022]'];
  const unknown = ['RUS', 'DUB', 'Русские субтитры', 'RUS SUB | Audio ENG', 'Audio ENG Subs RUS',
    'Audio: ENG, субтитры: русские', 'Дубляж без русского языка', 'Нет русской озвучки',
    'AC3 ENG | RUS SUB', 'Аудио: оригинал, русская дорожка отсутствует', 'Русский постер H264 AC3 ENG'];
  assert.equal(list([...unrelated.map(t => t + language), ...unknown.map(a => 'Круг (2022) | ' + a)]).length, 0);
  assert.equal(list(['Circle (2022) | AUDIO: RUS + ENG', 'Круг / Circle (2022) | Аудио: русский',
    'Круг (2022) | RUS MVO | ENG SUB', 'Круг (2022)' + language]).length, 4);
});

test('preserves explicit Russian sound labels in Jackett titles without trusting catalog language', () => {
  const rows = [
    'Круг / Circle (2022) WEB-DLRip 1080p | Рус. официальный дубляж | iTunes',
    'Круг / Circle [2022, фантастика, WEB-DL 1080p] 2xRus (DUB, MVO) + Eng | Sub Rus',
    'Круг (2022) [BDRemux] RUS (2xDUB) + ENG | 1920х1080 | AVC',
    'Круг (2022) | Звуковые дорожки: русский, английский | Субтитры: English',
    'Круг (2022) | Многоголосый закадровый (RUS)',
    'Круг (2022) | Язык аудио #1: русский | Субтитры русские',
    'Круг (2022) | Audio 1: Russian (Dubbed) | Subs: Eng + Rus'
  ];
  for (const title of rows) assert.equal(list([title]).length,1,title);
  assert.equal(list([rows[2]])[0].result.height,1080);
  for (const label of ['D, P, A, L1', 'MVO | RUS SUB', 'Dub ENG | 2xRUS subs', 'Audio: English, Russian subtitles',
    'RUS + ENG', 'DUB | RUS', 'без русского дубляжа', 'RUS (не озвучка)', 'DUB RUS SUB',
    'Audio: ENG, RUS SUB', 'DUB + Sub RUS', 'AC3 RUS subtitles']) {
    assert.equal(list(['Круг (2022) | ' + label]).length,0,label);
  }
});

test('does not confuse a year in a movie title with the release year', () => {
  const query = {...movie,title:'Круг 2049',original:'Circle 2049'};
  assert.equal(list(['Круг 2049 (2022)' + language],query).length,1);
  assert.equal(list(['Круг 2049 (2021)' + language],query).length,0);
});

test('RuTor InfoHash and RuTracker.RU MagnetUri survive Jackett proxy Link rewriting', () => {
  const base = {Title:'Круг (2022)', Description:'Круг (2022) | Русский дубляж', Link:'http://jackett/dl/test'};
  const rutracker = {...base,MagnetUri:'magnet:?xt=urn:btih:' + 'C'.repeat(40)};
  const rutor = {...base,InfoHash:'A'.repeat(40)};
  const rows = releases(movie,[['rutor',[rutor,base]],['rutracker-ru',[rutracker]]],'x');
  assert.deepEqual(rows.map(row => row.hash).sort(),['a'.repeat(40),'c'.repeat(40)]);
  assert.ok(rows.every(row => !JSON.stringify(row.result).includes('http')));
});

test('requires the requested episode or a matching season pack', () => {
  const good = ['Круг S01E03', 'Круг 1x03', 'Круг [Сезон 1, серии 1-10]',
    'Круг (1 сезон, 3 серия)', 'Circle [S1E1-10]', 'Круг [S01]'];
  const bad = ['Круг S01E30', 'Круг S02E03', 'Круг', 'Круг (1 сезон, 5 серия)',
    'Круг Сезон 1, серии 4-10', 'Круг S1E1-2'];
  const tagged = t => t + ' (2022)' + language;
  assert.equal(list(good.map(tagged), series).length, good.length);
  assert.equal(list(bad.map(tagged), series).length, 0);
});

test('chooses by actual file id, rejects ambiguous, wrong and sample files', () => {
  const pack = list(['Круг S01 (2022)' + language], series)[0].pack;
  const file = (id,path) => ({id, path, length:100});
  const all = [file(1,'sample.mkv'), file(9,'Круг.S01E03.mkv'), file(3,'Круг.S03E03.mkv'),file(7,'04.mp4')];
  assert.deepEqual(selectFile(all,series,pack), {index:9,length:100});
  assert.equal(selectFile([file(5,'03.mp4')], series, pack).index, 5);
  assert.throws(() => selectFile([file(3,'04.mkv')], series, pack), {status:422});
  assert.throws(() => selectFile(all, movie), {status:422});
  assert.throws(() => selectFile([file(1,'sample.mp4')], movie), {status:422});
});

test('allowlist, deduplication, 1080p compatibility, seed availability and CHiQ AV1 priority', () => {
  function row(id, quality, count) {
    return {...item('Круг (2022) ' + quality + language, id), Seeders:count};
  }
  const batches = [
    ['other', [row(0,'1080p',500)]],
    ['rutor', [row(1,'1080p H264',2), row(2,'1080p AV1',200), row(3,'2160p HEVC',25),
      row(4,'1080p H264',0), row(5,'1080p HEVC',20), {...row(9,'1080p',100),TrackerId:'other'}]],
    ['rutracker-ru', [row(1,'1080p H264',15), row(6,'720p',undefined)]]
  ];
  const rows = releases(movie,batches,'abc').map(r => r.result);
  assert.deepEqual(rows.map(r => r.seeds), [15,20,25,200,-1,0]);
  assert.equal(rows[0].provider,'RuTracker.RU');
  assert.deepEqual(releases({...movie,chiq:false},batches,'abc').map(r => r.result.seeds), [15,20,200,25,-1,0]);
});
