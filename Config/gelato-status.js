// The Status tab: what is set up in a way that doesn't work, and a few counts. The server finds the
// problems (Services/HealthService.cs) and names each with a code; the words are here. Asked for
// when the tab opens and on Refresh, never with the page.

import { errorText } from './configurationpage?name=gelato-common.js';

const LIBRARIES = { label: 'Jellyfin libraries', href: '#/dashboard/libraries' };
const TASKS = { label: 'Scheduled tasks', href: '#/dashboard/tasks' };
const USERS = { label: 'Jellyfin users', href: '#/dashboard/users' };

const TYPE_NAMES = {
  movies: 'movies', tvshows: 'shows', music: 'music', musicvideos: 'music videos', homevideos: 'home videos',
  boxsets: 'collections', books: 'books', photos: 'photos', playlists: 'playlists',
};

function list(names) {
  return names.length < 2 ? names.join('') : names.slice(0, -1).join(', ') + ' and ' + names[names.length - 1];
}

// The types a library's settings have sources for, in the words its page uses.
const SOURCE_TYPES = { Movie: 'movies', Series: 'shows', Season: 'seasons', Episode: 'episodes' };

// "details of shows and episodes, and pictures of shows"
function sources(p) {
  if ((p.Types || []).join() === (p.ImageTypes || []).join()) {
    return 'details and pictures of ' + list(p.Types.map(t => SOURCE_TYPES[t]));
  }
  const of = (what, types) => (types && types.length ? [what + list(types.map(t => SOURCE_TYPES[t]))] : []);
  return [...of('details of ', p.Types), ...of('pictures of ', p.ImageTypes)].join(', and ');
}

function when(iso) {
  return new Date(iso).toLocaleString(undefined, { dateStyle: 'medium', timeStyle: 'short' });
}

const IMPORT = 'Starts the import of all catalogs that are turned on, in the background.';
const IMPORTING = 'The import runs in the background. Titles show up in your library as they come in.';

// What is timed, as somebody notices it.
const TIMED = {
  Search: 'Searching',
  OpenMovie: 'Opening a movie from search',
  OpenSeries: 'Opening a series from search',
  Streams: 'Finding a title\'s streams',
  Playback: 'Getting a stream ready to play',
  VideoStart: 'First piece of a converted video',
  Jump: 'Jumping in a converted video',
  Preview: 'Loading a preview picture while scrubbing',
  Probe: 'Checking a stream\'s video, audio and subtitles',
  RemuxDb: 'Looking up media info on RemuxDB',
  Subtitles: 'Asking your addon for subtitles',
  CatalogImport: 'Importing a catalog',
};

// Where a stream lookup's time goes, and what helps.
const LOOKUP_PARTS = {
  addon: {
    is: 'waiting for your addon',
    helps: 'In AIOStreams, turn off the addons you can do without: the slowest one sets the pace. Give the others a ' +
      'shorter timeout.',
  },
  hosts: {
    is: 'finding the addresses of the servers the streams are on',
    helps: 'The DNS server Jellyfin uses is slow or doesn\'t answer. Check it on this machine, or in the settings of ' +
      'the container.',
  },
  rows: {
    is: 'reading what is stored for the title',
    helps: 'The disk with Jellyfin\'s database is slow. Keep Jellyfin\'s config folder on a local SSD, not on a network share.',
  },
  remuxdb: {
    is: 'waiting for RemuxDB',
    helps: 'This server doesn\'t reach RemuxDB well. Turn off Look up media info on RemuxDB on the Playback tab.',
    tab: 'playback',
  },
  save: {
    is: 'saving the streams',
    helps: 'Set a lower Global Limit in AIOStreams, under Filters > Result Limits, and keep Jellyfin\'s config folder on a ' +
      'local SSD, not on a network share.',
  },
};

const LATER = 'Titles you have keep what they show now. To change one, select Refresh metadata on it in Jellyfin, ' +
  'with Replace all metadata.';

// A code's words: what is wrong, what it does, what to do about it, and where. `noLibrary` is the
// page's own warning for a folder in no library. `will` says what the Fix button changes, `done`
// and `after` what is said once it did, `settings` that it changes Gelato's settings.
function words(p, noLibrary) {
  const kind = p.Kind === 'series' ? 'series' : 'movies';
  const Kind = p.Kind === 'series' ? 'Series' : 'Movies';
  const users = p.Users || [];
  const catalogs = p.Catalogs || [];
  const forUsers = users.length ? ' for ' + list(users) : '';
  // A catalog's own folder: its titles still have the default library to go to.
  const catalogOnly = !p.Severe && catalogs.length > 0;
  const tab = catalogOnly ? 'catalogs' : users.length ? 'userconfigs' : 'libraries';
  const plural = catalogs.length > 1;
  const instead = 'New titles of ' + (plural ? 'these catalogs' : 'this catalog') +
    ' go to your default library instead.';
  const subject = catalogOnly
    ? (plural ? 'The catalogs ' : 'The catalog ') + list(catalogs)
    : Kind + forUsers;
  const verb = (one, many) => (catalogOnly && !plural ? one : many);

  const pick = 'Puts new ' + kind + ' from the addon into your library ' + p.Library + '. Gelato gets a folder of its ' +
    'own in it if it has none yet. Your files stay as they are.';

  switch (p.Code) {
    case 'addon-missing':
      return {
        title: 'No addon is set',
        see: 'Search finds only what is in your library, and nothing can be streamed.',
        fix: 'Enter your AIOStreams URL and save, or run the setup assistant.',
        tab: 'addon',
      };
    case 'addon-down': {
      const why = {
        timeout: 'It took longer than 10 seconds.',
        unreachable: 'This server can\'t connect to it.',
        'no-manifest': 'Something answers there, but it isn\'t an addon.',
      }[p.Detail] || 'It answered with error ' + p.Detail + '.';
      return {
        title: 'The addon' + forUsers + ' doesn\'t answer',
        see: why + ' Until it does, search finds only what is in your library, and opened titles get no streams.',
        fix: 'Check that AIOStreams is running and that the URL is right.',
        tab: users.length ? 'userconfigs' : 'addon',
      };
    }
    case 'addon-no-streams':
      return {
        title: 'The addon' + forUsers + ' offers no streams',
        see: 'Titles show up but nothing plays.',
        fix: 'This is often the bare AIOStreams address. Copy the manifest URL AIOStreams shows after you save your ' +
          'configuration there.',
        tab: users.length ? 'userconfigs' : 'addon',
      };
    case 'addon-no-meta':
      return {
        title: 'The addon' + forUsers + ' offers no metadata',
        see: 'Titles you open from search or import from a catalog can\'t be added to the library.',
        fix: 'Add a metadata addon in AIOStreams, for example AIOMetadata or TMDB. If you have one there, it ' +
          'didn\'t answer AIOStreams: check that it is running.',
        tab: users.length ? 'userconfigs' : 'addon',
      };
    case 'addon-no-search':
      return {
        title: 'The addon' + forUsers + ' can\'t search' + (p.Kind ? ' for ' + kind : ''),
        see: 'Jellyfin\'s search finds ' + (p.Kind ? kind : 'titles') + ' only when they are in your library already.',
        fix: 'Turn on search for a metadata addon in AIOStreams. If it is on, that addon didn\'t answer AIOStreams: ' +
          'check that it is running.',
        tab: users.length ? 'userconfigs' : 'addon',
      };
    case 'search-not-back':
      return {
        title: 'Search' + (p.Kind ? ' for ' + kind : '') + ' is off for a few minutes' + forUsers,
        see: 'The addon had no search when Gelato last asked, probably because a metadata addon didn\'t answer ' +
          'AIOStreams. It has search again, but until Gelato asks again, search finds ' + (p.Kind ? kind : 'titles') +
          ' only when they are in your library already.',
        fix: 'Nothing to do: Gelato asks again about every 5 minutes. To have it now, select Refresh on the Catalogs tab.',
        tab: 'catalogs',
      };
    case 'catalog-unlisted':
      return {
        title: (plural ? 'Catalogs' : 'A catalog') + ' your addon no longer has: ' + list(catalogs),
        see: (plural ? 'They are' : 'It is') + ' turned on here but no longer imported. The titles you have stay.',
        fix: 'Nothing to do if you removed ' + (plural ? 'them' : 'it') + ' on purpose. Otherwise turn ' +
          (plural ? 'them' : 'it') + ' on again in AIOStreams.',
      };
    case 'no-folder':
      return {
        title: users.length
          ? list(users) + (users.length > 1 ? ' have' : ' has') + ' no library for ' + kind
          : 'No library is picked for ' + kind,
        see: 'Search shows no ' + kind + ' from the addon' + forUsers + '.',
        fix: 'Pick a library and save.' + (users.length ? ' A user with settings of their own doesn\'t get everyone\'s library.' : ''),
        done: users.length ? list(users) + ' can use the library for ' + kind + ' now' : 'New ' + kind + ' go to ' + p.Library + ' now',
        will: users.length
          ? 'Gives ' + list(users) + ' the library everyone uses for ' + kind + '.'
          : pick,
        settings: true,
        tab,
      };
    case 'not-writable':
      return {
        title: 'Jellyfin can\'t write to the folder for ' + kind + forUsers,
        see: 'Gelato has to put a small file there. As long as it can\'t, search and imports don\'t work.',
        fix: 'Give the user Jellyfin runs as write access to the folder. In Docker, check that it isn\'t mounted read-only.',
        path: p.Path,
        tab,
      };
    case 'no-library':
      return {
        title: subject + verb(' has', ' have') + ' no library to go to',
        see: catalogOnly ? 'The folder isn\'t in a Jellyfin library. ' + instead : noLibrary.see,
        fix: noLibrary.fix,
        done: 'New ' + kind + ' go to ' + p.Library + ' now',
        will: pick,
        settings: true,
        path: p.Path,
        tab,
        link: LIBRARIES,
      };
    case 'not-scanned':
      return {
        title: 'Jellyfin doesn\'t know the folder for ' + (catalogOnly ? list(catalogs) : kind + forUsers) + ' yet',
        see: 'It is part of the library ' + p.Library + ' but hasn\'t been scanned. ' +
          (catalogOnly ? instead : 'Until then search shows no ' + kind + ' from the addon.'),
        fix: 'Run Scan All Libraries, and check that the folder exists.',
        done: 'The library scan has started',
        will: 'Creates the folder if it is missing, and scans all libraries in the background.',
        after: 'The scan runs in the background. This can take a few minutes with a large library.',
        path: p.Path,
        link: LIBRARIES,
      };
    case 'other-spelling':
      return {
        title: 'The folder for ' + (catalogOnly ? list(catalogs) : kind + forUsers) + ' is written differently in Jellyfin',
        see: 'The library ' + p.Library + ' has it as ' + p.Detail + ', so Gelato doesn\'t find it. ' +
          (catalogOnly ? instead : 'Search shows no ' + kind + ' from the addon.'),
        fix: 'Pick another library, then ' + p.Library + ' again, and save.',
        done: 'The folder is saved the way Jellyfin has it',
        will: 'Saves the folder in Gelato\'s settings as ' + p.Detail + ', the way the library has it.',
        settings: true,
        path: p.Path,
        tab,
      };
    case 'wrong-type': {
      const type = TYPE_NAMES[p.Detail] || p.Detail;
      return {
        title: subject + verb(' goes', ' go') + ' to a library that can\'t show ' + (catalogOnly ? 'its titles' : 'them'),
        see: p.Library + ' is a ' + type + ' library, and Jellyfin doesn\'t list ' + kind + ' there. ' +
          (catalogOnly ? instead : ''),
        fix: 'Pick a ' + (p.Kind === 'series' ? 'shows' : 'movies') + ' library, or one with mixed content.',
        done: list(catalogs) + (plural ? ' use' : ' uses') + ' the default library now',
        will: 'Sets the library of ' + list(catalogs) + ' to Default, where ' + (plural ? 'their' : 'its') +
          ' titles go already.',
        settings: true,
        tab,
      };
    }
    case 'no-access':
      return {
        title: list(users) + ' can\'t open the library ' + p.Library,
        see: Kind + ' ' + (users.length > 1 ? 'they open' : 'this user opens') + ' from search go there, so they stay hidden from ' +
          (users.length > 1 ? 'them' : 'this user') + '.',
        fix: 'Give access to ' + p.Library + ' in Jellyfin, or pick another library here.',
        tab: 'userconfigs',
        link: USERS,
      };
    case 'source-off':
      return {
        title: 'Gelato is turned off in the library ' + p.Library,
        see: 'It isn\'t used for ' + sources(p) + '. Titles the other sources don\'t know can stay without a ' +
          'description, cast or pictures.',
        fix: 'In the library\'s settings, turn on Gelato under the metadata downloaders and image fetchers, and move ' +
          'it to the top.',
        done: 'Gelato is on in ' + p.Library,
        will: 'Turns Gelato on for ' + sources(p) + ' in the library ' + p.Library + ', first in the list. The other ' +
          'sources stay as they are, behind it.',
        after: 'New titles use Gelato from now on. ' + LATER,
        link: LIBRARIES,
      };
    case 'source-not-first':
      return {
        title: 'Gelato isn\'t first in the library ' + p.Library,
        see: p.Detail + ' comes before it for ' + sources(p) + ', so what your addon says is only used to fill gaps.',
        fix: 'Gelato works best at the top of the list. If you chose this order on purpose, leave it.',
        done: 'Gelato is first in ' + p.Library,
        will: 'Moves Gelato to the top for ' + sources(p) + ' in the library ' + p.Library + '. The other sources keep ' +
          'their order behind it.',
        after: 'New titles use Gelato first from now on. ' + LATER,
        link: LIBRARIES,
      };
    case 'previews-off':
      return {
        title: 'No preview pictures while scrubbing in the library ' + p.Library,
        see: 'Trickplay images are turned off there. With them on, Gelato shows a picture of the spot you scrub to, also ' +
          'for streams, and makes it when you get there.',
        fix: 'In the library\'s settings, turn on Enable trickplay image extraction. If the library also has files of your ' +
          'own, Jellyfin makes pictures for those too, in a daily task that can keep the server busy for a while.',
        done: 'Streams in ' + p.Library + ' have previews now',
        will: 'Turns on Enable trickplay image extraction in the library ' + p.Library + '. If it also has files of your ' +
          'own, Jellyfin makes pictures for those too, in a daily task that can keep the server busy for a while.',
        after: 'Start a stream and drag along the bar to see them.',
        link: LIBRARIES,
      };
    case 'many-versions': {
      const v = p.Versions;
      return {
        title: 'Many titles have a lot of versions',
        see: v.Titles.toLocaleString() + (v.Titles === 1 ? ' title has' : ' titles have') + ' more than 25, the most has ' +
          v.Most.toLocaleString() + '. Jellyfin loads a title with all its versions, so with fewer, pages open faster and ' +
          'the server needs less memory.' +
          (v.Full ? ' Gelato keeps the first 100 streams of a title, and ' + v.Full.toLocaleString() +
            (v.Full === 1 ? ' title has' : ' titles have') + ' that many: the rest is looked up for nothing.' : ''),
        fix: 'In AIOStreams, go to Filters > Result Limits, set Global Limit to 25 or less (Gelato\'s starter ' +
          'configuration has 15) and save. A title drops its extra versions the next time its streams are looked up. To ' +
          'clear them all now, run the Purge streams task: every title gets its streams again when you open it.',
        link: TASKS,
      };
    }
    case 'slow-streams': {
      const part = LOOKUP_PARTS[p.Detail];
      return {
        title: 'Streams take long to load',
        see: 'A title you open usually waits ' + p.Lookups.Milliseconds.toLocaleString() + ' ms for its streams, most of it ' +
          part.is + ' (the last ' + p.Lookups.Count + ' since the last restart).',
        fix: part.helps,
        tab: part.tab,
      };
    }
    case 'torrents-only':
      return {
        title: 'Some titles get only torrents, which can\'t be played',
        see: p.Torrents.Without.toLocaleString() + ' of the last ' + p.Torrents.Titles.toLocaleString() + ' titles ' +
          'Gelato looked up since the last restart have no other streams. Jellyfin can\'t play a torrent by itself.',
        fix: 'Turn on a debrid service in AIOStreams, or enter the URL of a Stremio streaming server on the Playback tab.',
        tab: 'playback',
      };
    case 'import-no-schedule':
      return {
        title: 'Catalogs aren\'t imported on their own',
        see: 'The Import Catalogs task has no schedule, so new titles come only when you start an import yourself.',
        fix: 'Add a trigger to the task, for example once a day. If you start imports yourself, leave it.',
        done: 'Your catalogs are imported once a day again',
        will: 'Gives the Import Catalogs task its usual schedule back: once a day.',
        link: TASKS,
      };
    case 'import-never':
      return {
        title: 'Your catalogs haven\'t been imported yet',
        see: 'Their titles aren\'t in your library until the first import.',
        fix: 'Wait for the next scheduled import, or start one now.',
        done: 'The import has started',
        will: IMPORT,
        after: IMPORTING,
        button: 'Import now',
        tab: 'catalogs',
      };
    case 'import-failed':
      return {
        title: 'The last catalog import failed',
        see: 'It stopped on ' + when(p.Detail) + ', so some titles may be missing.',
        fix: 'Start it again. If it fails again, the Jellyfin log says why.',
        done: 'The import has started',
        will: IMPORT,
        after: IMPORTING,
        button: 'Import now',
        tab: 'catalogs',
        link: TASKS,
      };
    case 'import-old':
      return {
        title: 'Your catalogs are out of date',
        see: 'The last import was on ' + when(p.Detail) + '.',
        fix: 'Check the schedule of the Import Catalogs task, or start an import now.',
        done: 'The import has started',
        will: IMPORT,
        after: IMPORTING,
        button: 'Import now',
        tab: 'catalogs',
        link: TASKS,
      };
    default:
      return { title: p.Code, see: '', fix: '' };
  }
}

function el(tag, className, text) {
  const e = document.createElement(tag);
  if (className) e.className = className;
  if (text !== undefined) e.textContent = text;
  return e;
}

function icon(name) {
  const e = el('span', 'material-icons ' + name);
  e.setAttribute('aria-hidden', 'true');
  return e;
}

// `isDirty` says whether the page has changes that aren't saved, `reload` reads its settings again.
export function createStatus({ page, openTab, noLibrary, copyText, askConfirm, isDirty, reload, openDialog }) {
  const root = page.querySelector('#tab-status');
  const found = root.querySelector('#statusProblems');
  const numbers = root.querySelector('#statusNumbers');
  const times = root.querySelector('#statusTimes');
  const btnRefresh = root.querySelector('#btnRefreshStatus');
  const btnReport = root.querySelector('#btnStatusReport');
  // The answers of an earlier opening of the tab are dropped.
  let run = 0;
  // What the last fix did: { title, see, ok }, shown above the problems until the next check.
  let done = null;

  const TAB_LINKS = { addon: 'Addon tab', libraries: 'Libraries tab', catalogs: 'Catalogs tab', userconfigs: 'Users tab',
    playback: 'Playback tab' };

  // Texts only, never HTML: names come from the addon and the libraries.
  function problemRow(p) {
    const w = words(p, noLibrary);
    const row = el('div', 'statusRow ' + (p.Tip ? 'tip' : p.Severe ? 'bad' : 'warn'));
    row.appendChild(icon(p.Tip ? 'lightbulb_outline' : p.Severe ? 'error_outline' : 'warning_amber'));
    const text = el('div', 'statusText');
    text.append(el('div', 'statusTitle', w.title), el('div', 'statusSee', w.see));
    if (w.path) text.appendChild(el('code', 'statusPath', w.path));
    text.appendChild(el('div', 'statusFix', w.fix));

    const links = el('div', 'statusLinks');
    if (p.CanFix && w.will) {
      const btn = el('button', 'raised emby-button statusFixButton', w.button || 'Fix');
      btn.type = 'button';
      btn.setAttribute('aria-label', (w.button || 'Fix') + ': ' + w.title);
      btn.onclick = () => fix(p, w, btn);
      links.appendChild(btn);
    }
    if (w.tab) {
      const a = el('a', 'button-link', TAB_LINKS[w.tab]);
      a.href = '#';
      a.onclick = e => {
        e.preventDefault();
        openTab(w.tab);
      };
      links.appendChild(a);
    }
    if (w.link) {
      const a = el('a', 'button-link', w.link.label);
      a.href = w.link.href;
      // A tab of its own: this page keeps what isn't saved.
      a.target = '_blank';
      links.appendChild(a);
    }
    if (p.Code === 'no-library') {
      const a = el('a', 'button-link', 'Copy folder');
      a.href = '#';
      a.onclick = async e => {
        e.preventDefault();
        await copyText(p.Path);
        a.textContent = 'Copied';
        setTimeout(() => { a.textContent = 'Copy folder'; }, 1500);
      };
      links.appendChild(a);
    }
    if (links.childElementCount) text.appendChild(links);
    row.appendChild(text);
    return row;
  }

  const same = (a, b) => a.Code === b.Code && a.Kind === b.Kind && a.LibraryId === b.LibraryId;

  // One problem, after the user saw what changes. The server is only told which one it is.
  async function fix(p, w, btn) {
    const lost = w.settings && isDirty() ? ' The changes on this page you haven\'t saved are lost.' : '';
    if (!await askConfirm(w.title, w.will + lost, w.button || 'Fix')) return;
    btn.disabled = true;
    btn.textContent = 'Working…';
    let failed = null;
    try {
      await window.ApiClient.ajax({
        type: 'POST',
        url: window.ApiClient.getUrl('gelato/health/fix'),
        data: JSON.stringify({ Code: p.Code, Kind: p.Kind, LibraryId: p.LibraryId }),
        contentType: 'application/json',
      });
    } catch (e) {
      console.error(e);
      // 404: it went by itself meanwhile, and the check below shows that.
      if (e.status !== 404) failed = await errorText(e);
    }
    if (w.settings && !failed) reload();
    const server = await load(() => {
      done = failed
        ? { ok: false, title: 'That didn\'t work', see: failed }
        : { ok: true, title: w.done, see: w.after };
      return done;
    });
    if (failed || !server) return;
    if (p.Code !== 'not-scanned' && server.Problems?.some(x => same(x, p))) {
      done = { ok: false, title: 'The fix ran, but the problem is still there', see: 'The Jellyfin log may say why.' };
      found.firstChild.replaceWith(messageRow('bad', 'error_outline', done.title, done.see));
      return;
    }
    // A scan runs on: look again until Jellyfin knows the folder, for a minute.
    let now = server;
    for (let i = 0; i < 20 && now?.Problems?.some(x => x.Code === 'not-scanned'); i++) {
      await new Promise(r => setTimeout(r, 3000));
      if (!root.isConnected || !root.classList.contains('shown')) return;
      now = await load(() => done, true);
      if (!now) return;
    }
  }

  function messageRow(kind, iconName, title, see) {
    const row = el('div', 'statusRow ' + kind);
    if (iconName) row.appendChild(icon(iconName));
    else row.appendChild(el('span', 'gelatoSpin'));
    const text = el('div', 'statusText');
    text.appendChild(el('div', 'statusTitle', title));
    if (see) text.appendChild(el('div', 'statusSee', see));
    row.appendChild(text);
    return row;
  }

  // Both answers in one list, the worst first; the addon's comes when it comes. Tips are apart:
  // with nothing but tips, everything is fine.
  function renderProblems(server, addon) {
    const all = [...(addon?.Problems || []), ...(server?.Problems || [])];
    const problems = all.filter(p => !p.Tip).sort((a, b) => (b.Severe ? 1 : 0) - (a.Severe ? 1 : 0));
    const tips = all.filter(p => p.Tip);
    const rows = problems.map(problemRow);
    for (const answer of [server, addon]) {
      if (answer?.error) rows.push(messageRow('warn', 'warning_amber', 'Part of the check didn\'t run', answer.error));
    }
    if (!server) rows.push(messageRow('busy', null, 'Checking your libraries…'));
    if (!addon) rows.push(messageRow('busy', null, 'Asking your addon…'));
    if (!rows.length) {
      rows.push(messageRow('ok', 'check_circle', 'Everything looks fine',
        'Your addon answers, and your libraries are set up the way Gelato needs them.'));
    }
    if (done) {
      rows.unshift(messageRow(done.ok ? 'ok' : 'bad', done.ok ? 'check_circle' : 'error_outline', done.title, done.see));
    }
    if (tips.length) {
      rows.push(el('h4', 'statusTips', tips.length === 1 ? 'A tip' : 'Tips'), ...tips.map(problemRow));
    }
    found.replaceChildren(...rows);
  }

  // Counts up to the number the first time it shows; a refresh just sets it.
  let counted = false;
  function countUp(target, value) {
    const show = v => { target.textContent = v.toLocaleString(); };
    show(value);
    if (counted || value < 2 || matchMedia('(prefers-reduced-motion: reduce)').matches) return;
    const start = performance.now();
    const step = now => {
      const t = Math.min(1, Math.max(0, now - start) / 700);
      show(Math.round(value * (1 - (1 - t) ** 3)));
      if (t < 1 && target.isConnected) requestAnimationFrame(step);
    };
    requestAnimationFrame(step);
  }

  // A kind of title: how many there are, and how they split into streamed ones and files.
  function titleTile(kind, label, iconName, streamed, files) {
    const tile = el('div', 'statusTile big ' + kind);
    const number = el('div', 'statusNumber');
    countUp(number, streamed + files);
    const bar = el('div', 'statusBar');
    const part = el('span');
    part.style.width = (streamed + files ? streamed * 100 / (streamed + files) : 0) + '%';
    bar.appendChild(part);
    const split = files
      ? streamed.toLocaleString() + ' streamed · ' + files.toLocaleString() + ' your own files'
      : streamed ? 'All streamed' : 'None yet';
    tile.append(icon(iconName), number, el('div', 'statusLabel', label), bar, el('div', 'statusHint', split));
    return tile;
  }

  function factTile(visual, value, label, hint) {
    const tile = el('div', 'statusTile');
    const text = el('div', 'statusText');
    text.append(value, el('div', 'statusLabel', label));
    if (hint) text.appendChild(el('div', 'statusHint', hint));
    tile.append(visual, text);
    return tile;
  }

  function ago(iso) {
    const minutes = Math.round((Date.now() - new Date(iso)) / 60000);
    if (minutes < 1) return 'Just now';
    const say = (n, unit) => n + ' ' + unit + (n === 1 ? '' : 's') + ' ago';
    if (minutes < 60) return say(minutes, 'minute');
    if (minutes < 48 * 60) return say(Math.round(minutes / 60), 'hour');
    return say(Math.round(minutes / 1440), 'day');
  }

  // What is worth a line but no tile: what the unreleased filter hides.
  function lines({ Hidden: h }) {
    const out = [];
    if (h) {
      const some = [[h.Movies, 'movie', 'movies'], [h.Series, 'series', 'series'], [h.Episodes, 'episode', 'episodes']]
        .filter(([n]) => n).map(([n, one, many]) => n.toLocaleString() + ' ' + (n === 1 ? one : many));
      const p = el('p', 'statusLine', (some.length ? list(some) + (h.Movies + h.Series + h.Episodes === 1 ? ' is' : ' are')
        : 'Nothing is') + ' hidden because ' + (h.Movies + h.Series + h.Episodes > 1 ? 'they aren\'t' : 'it isn\'t') + ' released yet. ');
      const a = el('a', 'button-link', 'Change on the Search tab');
      a.href = '#';
      a.onclick = e => {
        e.preventDefault();
        openTab('search');
      };
      p.appendChild(a);
      out.push(p);
    }
    return out;
  }

  // What somebody waited for first, then what ran in the background.
  function renderTimes(all) {
    if (!all.length) {
      times.replaceChildren(el('p', 'statusSee', 'Nothing yet. Search for something, open a title or play one, then select Refresh.'));
      return;
    }
    const table = el('table', 'statusTimes');
    const row = (tag, cells) => {
      const tr = el('tr');
      cells.forEach((cell, i) => {
        const c = el(i ? tag : 'th');
        c.scope = tag === 'th' ? 'col' : i ? '' : 'row';
        c.append(...[cell].flat());
        tr.appendChild(c);
      });
      return tr;
    };
    const ms = value => value === null || value === undefined ? '–' : value.toLocaleString() + ' ms';
    const body = el('tbody');
    for (const t of all) {
      const notes = [t.Count === 1 ? 'Once' : t.Count.toLocaleString() + ' times'];
      if (!t.Waited) notes.push('in the background');
      if (t.Failed) notes.push(t.Failed.toLocaleString() + ' failed');
      if (t.TimedOut) notes.push(t.TimedOut.toLocaleString() + ' took too long and ' + (t.TimedOut === 1 ? 'was' : 'were') + ' given up');
      body.appendChild(row('td', [
        [el('div', 'statusLabel', TIMED[t.Operation] || t.Operation), el('div', 'statusHint', notes.join(' · '))],
        ms(t.Median), ms(t.P95)]));
    }
    const head = el('thead');
    head.appendChild(row('th', ['', 'Median', 'p95']));
    table.append(head, body);
    times.replaceChildren(table);
  }

  // The report is shown before it is copied: it is meant to be posted in public.
  async function showReport() {
    btnReport.disabled = true;
    let text;
    try {
      text = (await window.ApiClient.getJSON(window.ApiClient.getUrl('gelato/health/report'))).Text;
    } catch (e) {
      console.error(e);
      done = { ok: false, title: 'The report couldn\'t be made', see: await errorText(e) };
      found.prepend(messageRow('bad', 'error_outline', done.title, done.see));
      return;
    } finally {
      btnReport.disabled = false;
    }
    const dialog = openDialog(`
      <form>
        <h2 style="margin-top: 0;">Report for a GitHub issue</h2>
        <p class="statusSee">This is all that gets copied. It has no addresses, keys, names, folders or titles in it.</p>
        <textarea class="emby-textarea statusReport" readonly aria-label="Report"></textarea>
        <div style="display: flex; gap: 1em; justify-content: flex-end; margin-top: 1em;">
          <button type="button" class="raised emby-button">Close</button>
          <button type="submit" class="raised button-submit emby-button">Copy</button>
        </div>
      </form>`);
    dialog.style.maxWidth = '46em';
    const area = dialog.querySelector('textarea');
    area.value = text;
    const btnCopy = dialog.querySelector('button[type="submit"]');
    dialog.querySelector('form').onsubmit = async e => {
      e.preventDefault();
      let copied = false;
      try {
        // Only on https and localhost.
        await navigator.clipboard.writeText(text);
        copied = true;
      } catch (_) {
        // From the field itself: nothing outside an open dialog can be selected.
        area.focus();
        area.select();
        copied = document.execCommand('copy');
      }
      btnCopy.textContent = copied ? 'Copied' : 'Press Ctrl+C';
      setTimeout(() => { btnCopy.textContent = 'Copy'; }, 2000);
    };
    dialog.querySelector('button[type="button"]').onclick = () => dialog.remove();
    dialog.oncancel = () => dialog.remove();
    btnCopy.focus();
  }

  function renderNumbers(answer) {
    const { Counts: c, Import: i } = answer;
    const titles = el('div', 'statusTiles');
    titles.append(
      titleTile('movies', 'Movies', 'movie', c.Streamed.Movies, c.Files.Movies),
      titleTile('series', 'Series', 'tv', c.Streamed.Series, c.Files.Series),
      titleTile('episodes', 'Episodes', 'video_library', c.Streamed.Episodes, c.Files.Episodes));

    const count = value => {
      const e = el('div', 'statusNumber');
      countUp(e, value);
      return e;
    };
    const badge = name => {
      const e = el('div', 'statusBadge');
      e.appendChild(icon(name));
      return e;
    };
    const share = c.Versions ? Math.floor(c.VersionsWithInfo * 100 / c.Versions) : 0;
    const ring = el('div', 'statusRing');
    ring.style.setProperty('--share', share + '%');
    ring.appendChild(el('span', '', share + '%'));

    const facts = el('div', 'statusTiles');
    facts.append(
      factTile(c.Versions ? ring : badge('dns'), count(c.Versions), 'Stored streams',
        c.Versions ? share + '% with known video, audio and subtitles' : 'They come when you open a title'),
      factTile(badge('travel_explore'), count(c.OpenedNotPlayed), 'Opened from search, not played yet'),
      factTile(badge('sync'), el('div', 'statusNumber', i.Running ? 'Running now' : i.LastEnd ? ago(i.LastEnd) : 'No run recorded'),
        'Last catalog import', (i.Catalogs === 1 ? '1 catalog is on' : (i.Catalogs || 'No') + ' catalogs are on') +
          (i.LastEnd && !i.Running ? ' · ' + when(i.LastEnd) : '')));
    numbers.replaceChildren(titles, facts, ...lines(answer));
    counted = true;
  }

  // `outcome` gives what a fix did, to show with the check after it. `quiet` leaves the page as it
  // is until the answer is there. Resolves to the server's answer, or null when another check began.
  async function load(outcome, quiet) {
    const mine = ++run;
    const told = typeof outcome === 'function' ? outcome() : null;
    let server = null;
    let addon = null;
    const show = () => {
      done = told;
      renderProblems(server, addon);
    };
    btnRefresh.disabled = true;
    if (!quiet) show();
    const ask = async path => {
      try {
        return await window.ApiClient.getJSON(window.ApiClient.getUrl(path));
      } catch (e) {
        console.error(e);
        return { error: await errorText(e) };
      }
    };
    await Promise.all([
      ask('gelato/health').then(res => {
        if (mine !== run) return;
        server = res;
        if (!quiet || addon) show();
        if (res.Counts) renderNumbers(res);
        else numbers.replaceChildren(el('p', 'statusSee', 'The numbers couldn\'t be loaded.'));
        if (res.Timings) renderTimes(res.Timings);
        else times.replaceChildren(el('p', 'statusSee', 'The times couldn\'t be loaded.'));
      }),
      ask('gelato/health/addon').then(res => {
        if (mine !== run) return;
        addon = res;
        if (!quiet || server) show();
      }),
    ]);
    if (mine !== run) return null;
    btnRefresh.disabled = false;
    return server;
  }

  btnRefresh.onclick = () => load();
  btnReport.onclick = showReport;
  return { load: () => load() };
}
