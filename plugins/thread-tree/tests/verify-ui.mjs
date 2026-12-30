// node plugins/thread-tree/tests/verify-ui.mjs [screenshot-directory]
import { spawn } from 'node:child_process';
import { once } from 'node:events';
import { existsSync, readFileSync } from 'node:fs';
import { mkdir, mkdtemp, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';

const output = process.argv[2];
const read = path => readFileSync(new URL('../' + path, import.meta.url), 'utf8');
const bundle = (...names) => names.map(name => read('panel/' + name)).join('\n');
const panel = read('panel/index.html')
  .replace('<!--VERSION-->', JSON.parse(read('.codex-plugin/plugin.json')).version)
  .replace('<!--STYLE-->', () => `<style>${bundle('style.css', 'board.css', 'timeline.css')}</style>`)
  .replace('<!--SCRIPT-->', () => `<script>${bundle('board.js', 'timeline.js', 'app.js')}</script>`);

function snapshot(large = false) {
  const capturedAt = Date.now();
  const ago = minutes => capturedAt - minutes * 60000;
  const id = n => `${String(n).padStart(8, '0')}-1234-4567-8000-000000000000`;
  function root(n, title, project, agentCount) {
    return { id: id(n), title, cwd: 'E:\\Projects\\' + project, agentCount, createdAt: ago(n * 60), updatedAt: ago(n * n) };
  }
  const roots = [
    root(1, '重构文档站的全文搜索', 'atlas-docs', 7),
    root(2, '检查桌面客户端的更新流程', 'desktop', 2),
    root(3, '整理每周发布说明', 'release-notes', 0),
    root(4, '导出历史版本的示例数据', 'archive', 0),
  ];
  const agents = [];
  function agent(n, parent, path, role, nickname, status = 'open') {
    const createdAt = n < 100 ? ago(60 - 2 * n) : ago(20) + n * 1000;
    agents.push({ id: id(n), parentId: id(parent), path: '/root/' + path, role, nickname,
      model: 'gpt-6', status, createdAt, updatedAt: createdAt + 60000 });
  }
  agent(10, 1, 'principal_web', 'principal', 'Iris');
  agent(11, 10, 'principal_web/worker_search', 'worker', 'Kai');
  agent(12, 11, 'principal_web/worker_search/awaiter_tests', 'awaiter', 'Luna', 'closed');
  agent(13, 10, 'principal_web/worker_layout', 'worker', 'Mika');
  agent(14, 1, 'principal_api', 'principal', 'Finn');
  agent(15, 14, 'principal_api/explorer_index', 'explorer', 'Ada', 'closed');
  agent(16, 1, 'principal_review', 'principal', 'Noah');
  agent(17, 2, 'worker_setup', 'worker', 'Vera', 'closed');
  agent(18, 2, 'worker_setup', 'worker', 'Leon');

  const channels = [], posts = [];
  function channel(n, name, description) {
    channels.push({ rootId: id(n), name, description });
  }
  function post(n, channel, author, text, minutes, thread = n, root = 1) {
    posts.push({ rootId: id(root), id: id(n), threadId: id(thread), channel, text,
      author: author === 1 ? '/root' : agents.find(a => a.id === id(author)).path, createdAt: ago(minutes) });
  }
  channel(1, 'design', '界面设计和交互细节');
  channel(1, 'release', '联调和发布检查');
  channel(2, 'release', '桌面版更新');
  post(20, 'design', 1, '搜索结果按章节分组。请确认键盘导航和窄屏下的交互。', 30);
  post(21, 'release', 14, '索引已完成更新，接口支持按标题和正文检索。', 18);
  post(22, 'design', 10, '键盘导航已接入，按上下键选择结果，回车跳转到原文。', 14, 20);
  post(23, 'release', 16, '抽查了中英文混排的文档，标题和摘要都能正常显示。', 8);
  post(24, 'design', 11, '窄屏下改为单列展示，返回列表时保留关键词和滚动位置。', 3, 20);
  post(25, 'release', 17, '已验证安装流程。', 2, 25, 2);
  if (large) {
    // Keep the original search branch on the last page of 564 direct agents.
    roots[0].agentCount = 834;
    for (let i = 0; i < 561; i++) agent(100 + i, 1, 'principal_docs_' + i, 'principal', 'Docs ' + i);
    for (let i = 0; i < 266; i++) agent(700 + i, 100 + i, 'principal_docs_' + i + '/worker_build', 'worker', 'Build');
    for (let i = 0; i < 3412; i++) post(10000 + i, 'release', 1, '示例记录 ' + i, 1);
    for (let i = 0; i < 42; i++) post(20000 + i, 'release', 1, '讨论回复 ' + i, 1, 10000);
  }
  const subscriptions = [1, 10, 11, 12].map(n => ({
    rootId: id(1), agentId: id(n), channels: ['design'], threads: []
  }));
  return { capturedAt, roots, agents, board: { state: 'ok', channels, posts, subscriptions } };
}

// These functions run in the blank host page. Only the panel runs in the iframe.
function host(html, data) {
  const frame = document.createElement('iframe');
  frame.style = 'position:fixed;inset:0;border:0;width:100%;height:100%';
  const pending = [], methods = [];
  window.onmessage = ({ source, data: request }) => {
    if (source !== frame.contentWindow) return;
    methods.push(request.method);
    const reply = result => source.postMessage({ jsonrpc: '2.0', id: request.id, result }, '*');
    if (request.method === 'ui/initialize') {
      reply({ protocolVersion: request.params.protocolVersion, hostCapabilities: {},
        hostInfo: { name: 'test', version: '1' },
        hostContext: { locale: 'zh-CN', theme: 'dark', displayMode: 'fullscreen' } });
    }
    if (request.method === 'tools/call') pending.push({ params: request.params, reply });
  };
  const $ = selector => frame.contentDocument.querySelector(selector);
  const visible = selector => Boolean($(selector)?.getClientRects().length);
  const count = selector => [...frame.contentDocument.querySelectorAll(selector)].filter(e => e.getClientRects().length).length;
  const check = (condition, message) => { if (!condition) throw Error(message); };
  const click = selector => {
    check(visible(selector), 'Cannot click ' + selector);
    $(selector).click();
  };
  const input = (selector, value) => {
    const el = $(selector);
    el.value = value;
    el.dispatchEvent(new Event(el.tagName === 'SELECT' ? 'change' : 'input', { bubbles: true }));
  };
  async function until(predicate, message) {
    const start = performance.now();
    while (!predicate()) {
      check(performance.now() - start < 4000, [message, methods.join(', '), $('#error')?.textContent].join(' | '));
      await new Promise(resolve => setTimeout(resolve, 20));
    }
  }
  async function respond(result, args = {}, name = 'thread_tree_snapshot') {
    await until(() => pending.length, 'Expected a request for ' + name);
    const { params, reply } = pending.shift();
    check(params.name === name && Object.keys(params.arguments).length === Object.keys(args).length &&
      Object.entries(args).every(([key, value]) => JSON.stringify(params.arguments[key]) === JSON.stringify(value)),
      'Unexpected tool call ' + JSON.stringify(params));
    reply(result);
  }
  const thread = i => `#threads button[data-id="${data.roots[i].id}"]`;
  const agent = i => `#tree li[data-id="${data.agents[i].id}"]`;
  Object.assign(window, { frame, data, pending, methods, $, visible, count, check, click, input, until, respond, thread, agent });
  document.body.replaceChildren(frame);
  frame.srcdoc = html;
}

async function initial() {
  await respond({ structuredContent: data });
  await until(() => visible(thread(0)), 'Missing thread directory');
  const handshake = methods.filter(m => ['ui/initialize', 'ui/notifications/initialized', 'tools/call'].includes(m));
  check(handshake.join() === 'ui/initialize,ui/notifications/initialized,tools/call', 'Unexpected startup sequence');
  check($('#refresh').textContent.includes('刷新') && $('#snapshot-time').textContent.trim(), 'Missing locale or snapshot time');
  check(frame.contentWindow.getComputedStyle(frame.contentDocument.documentElement).colorScheme.includes('dark'),
    'The panel needs a dark color scheme');
}

function treeChecks() {
  check(visible('#tree') && count('#tree li[data-id]') === 8, 'Expected expanded root and seven agents');
  check($(thread(0)).ariaCurrent === 'true', 'Newest thread not selected');
  click('#with-agents');
  check(count('#threads button[data-id]') === 2, 'With-agents filter');
  click('#with-agents');
  for (const term of ['桌面', 'DESKTOP', data.roots[1].id]) {
    input('#thread-search', term);
    check(count('#threads button[data-id]') === 1 && visible(thread(1)), 'Directory search ' + term);
  }
  input('#thread-search', '');
  click(thread(2));
  check($('#tree-title').textContent.includes(data.roots[2].title) && !visible(agent(0)), 'Thread without agents');
  click(thread(0));
  click(agent(0) + ' .toggle');
  check(!visible(agent(1)) && visible(agent(4)), 'Fold one branch');
  click('#collapse-all');
  check(count('#tree li[data-id]') === 4, 'Fold all except the first level');
  click('#show-levels');
  const levels = [...frame.contentDocument.querySelectorAll('#level-rows tr')].map(row =>
    [...row.cells].slice(1).map(cell => Number(cell.className === 'speakers' ? cell.childNodes[1].textContent : cell.textContent)));
  // Nodes, posting nodes, subscribed nodes, top-level posts, replies.
  check(JSON.stringify(levels) === JSON.stringify([[1,1,1,1,0], [3,3,1,2,1], [3,1,1,0,1], [1,0,1,0,0]]),
    'Level statistics across folded branches, including silent subscribers');
  click('#close-levels');
  for (const term of ['awaiter_tests', 'Luna', 'awaiter', data.agents[2].id]) {
    input('#agent-search', term);
    check([0, 1, 2].every(i => visible(agent(i))) && !visible(agent(3)), 'Search with ancestor chain ' + term);
  }
  input('#agent-search', '');
  click('#expand-all');
  click(agent(0) + ' .focus-branch');
  check(visible(agent(2)) && !visible(agent(4)), 'Focus one branch');
  click('#whole-tree');
  check(visible(agent(4)), 'Return to complete tree');
  click(agent(2) + ' .inspect');
  const details = $('#details').textContent;
  check(visible('#details') && details.includes(data.agents[2].id) && details.includes(data.agents[2].path), 'Node details');
  let copied;
  Object.defineProperty(frame.contentWindow.navigator, 'clipboard', { value: { writeText: text => { copied = text; } } });
  click('#copy-id');
  check(copied === data.agents[2].id, 'Copy thread ID');
  click('#close-details');
  click('#show-board');
  check(count('.discussion') === 3 && !visible('.reply'), 'Only current thread discussions, replies folded');
  click('.discussion .toggle-replies');
  check(count('.reply') === 2, 'Most recently active discussion first');
}

async function boardChecks() {
  input('#channel-filter', 'release');
  check(count('.discussion') === 2, 'Channel filter');
  input('#channel-filter', '');
  input('#board-search', '滚动位置');
  check(count('.discussion') === 1 && count('.reply.match') === 1 && $('.discussion').textContent.includes('键盘导航'),
    'Reply search lost original post');
  click('#show-tree');
  click(agent(1) + ' .posts');
  check(visible('#clear-author') && !$('#board-search').value && count('.reply.match') === 1, 'Tree to Board author filter');
  click('#clear-author');
  check(count('.discussion') === 3, 'Clear author filter');
  click('#show-tree');
  click('#collapse-all');
  click('#show-board');
  input('#board-search', '滚动位置');
  click('.reply.match .locate');
  await until(() => visible(agent(1) + '.located'), 'Board to tree should reveal the matching agent');
  click(thread(1));
  click('#show-board');
  check(count('.discussion') === 1 && !visible('.discussion .locate'), 'Ambiguous authors cannot identify an agent');
  click('#show-levels');
  check($('#unassigned').textContent.includes('1 条'), 'An unmatched author must be called out');
  click('#close-levels');
  click('#show-tree');
  click(thread(0));
  click('#collapse-all');
  input('#thread-search', '文档');
  check(methods.filter(m => m === 'tools/call').length === 1, 'Local navigation requested another snapshot');
}

async function refreshChecks(chunks, marker) {
  const before = $('#snapshot-time').textContent;
  click('#refresh');
  click('#refresh');
  await respond({ isError: true, content: [{ type: 'text', text: 'Read failed ' + marker }] });
  await until(() => visible('#error') && !$('#refresh').disabled, 'Refresh failure not reported');
  check($('#snapshot-time').textContent === before && visible(agent(0)), 'Failed refresh discarded the last snapshot');
  check($('#error').textContent.includes(marker) && !$('[data-marker]'), 'Error must display as plain text');
  click('#refresh');
  await respond({ structuredContent: { chunk: chunks[0], continuation: 'next' } });
  await respond({ structuredContent: { chunk: chunks[1], continuation: null } }, { continuation: 'next' });
  await until(() => !$('#refresh').disabled && !visible('#error'), 'Refresh did not recover');
  check($('#tree-title').textContent.includes(marker) && !$('[data-marker]'), 'Chunked title must display as plain text');
  check($('#snapshot-time').textContent !== before && $('#thread-search').value === '文档'
    && $(thread(0)).ariaCurrent === 'true' && !visible(agent(1)),
    'Refresh lost selection, directory filter or folded branches');
  click('#show-board');
  check($('.discussion').textContent.includes(marker) && !$('[data-marker]'), 'Post must display as plain text');
  check(methods.filter(m => m === 'tools/call').length === 4, 'Extra snapshot requests');

  data.board = { state: 'unavailable', channels: [], posts: [] };
  click('#refresh');
  await respond({ structuredContent: data });
  await until(() => visible('.board-notice') && !visible('.discussion'), 'Unavailable Board should replace stale posts');
  click('#show-tree');
  check(visible(agent(0)), 'Board failure hid the tree');
  click('#refresh');
  await respond({ structuredContent: { ...data, roots: [], agents: [] } });
  await until(() => visible('#empty') && !visible('#tree'), 'Empty snapshot should clear stale threads');
}

async function narrowChecks() {
  check(!visible('#tree') && visible('#threads'), 'Narrow screen should start at the directory');
  click(thread(0));
  await until(() => visible('#tree') && visible('#back'), 'Missing narrow-screen tree');
  check(!visible('#threads'), 'Directory still visible beside narrow tree');
  check(frame.contentDocument.documentElement.scrollWidth <= frame.clientWidth, 'Narrow tree overflows page');
}

async function largeChecks() {
  check($('#page').options.length === 15 && count('#tree > li > ul > li') === 40 && !visible(agent(0)), 'Page one');
  click('#next');
  check($('#page').value === '1', 'Next page');
  click('#prev');
  click('#only-branches');
  check($('#page').options.length === 7 && count('#tree > li > ul > .branch') === 40, 'Only direct agents with children');
  input('#agent-search', 'Luna');
  check(visible(agent(2)) && visible(agent(0)), 'Search outside current page');
  input('#agent-search', '');
  check(!visible(agent(2)) && $('#page').value === '0', 'Clearing search should restore the page');
  click('#show-board');
  check(count('.discussion') === 20, 'Expected first page of discussions');
  const first = $('.discussion').dataset.id;
  click('.discussion .toggle-replies');
  check(count('.reply') === 20 && $('.replies').textContent.includes('讨论回复 41'), 'Show newest replies first');
  input('.replies .board-pages select', '0');
  check(count('.reply') === 2 && $('.replies').textContent.includes('讨论回复 0'), 'Earliest reply page');
  input('.board-summary .board-pages select', '1');
  check($('.discussion').dataset.id !== first && count('.discussion') === 20, 'Page two of discussions');
  input('#board-search', '滚动位置');
  click('.reply.match .locate');
  await until(() => visible(agent(1) + '.located'), 'Off-page author not revealed');
  check($('#page').value === '14' && $('#next').disabled, 'Locate should open the last page');
  check(methods.filter(m => m === 'tools/call').length === 1, 'Paging must be local');
}

async function authorChecks() {
  click(thread(1));
  click('#show-board');
  check(count('.locate') === 1, 'Only the author in this tree can be linked');
  click('.locate');
  check(visible(agent(7) + '.located') && !visible(agent(8) + ' .posts'), 'Author ID resolves duplicate paths');
  click(agent(7) + ' .posts');
  check(count('.discussion') === 1, 'Author filter must exclude different authors at the same path');
}

async function subscriptionChecks() {
  const [head, named, reply, mine, otherReply, elsewhere] = data.board.posts;
  const open = mode => {
    click(agent(6) + ' .inspect');
    click('#view-' + mode);
  };
  const matches = (...posts) => count('.discussion .match') === posts.length && posts.every(post =>
    visible(`.match[data-id="${post.id}"]`) && $('.discussions').textContent.includes(post.text));
  open('posts');
  check(matches(mine), 'Node details should show only this agent’s own posts');
  click('#show-tree');
  open('subscriptions');
  input('#subscription-target', 'c:design');
  check(matches(head) && !visible('.reply'), 'A channel subscription covers top-level posts only');
  input('#subscription-target', 't:' + head.id);
  check(matches(reply, otherReply) && $('.post').textContent.includes(head.text), 'Thread subscription lost reply context');
  click('#show-tree');
  click(agent(6) + ' .subscriptions');
  check(matches(head, reply, otherReply), 'Tree shortcut should display all current subscription targets');
  await new Promise(requestAnimationFrame);
  check(!pending.length, 'Inspecting subscriptions must not read notification history');

  const reviewer = data.agents[6];
  const args = { rootId: head.rootId, agentIds: [reviewer.id], through: data.capturedAt };
  const inbox = result => respond({ structuredContent: {
    results: [{ agentId: reviewer.id, partial: false, items: [], changes: [], ...result }]
  } }, args, 'thread_tree_activity');
  click('#show-tree');
  open('inbox');
  await inbox({ unavailable: true });
  await until(() => visible('#retry-inbox'), 'Failed notification reads should offer a retry');
  click('#retry-inbox');
  const receipt = ({ id, threadId, createdAt }) => ({ id, threadId, receivedAt: createdAt + 1000 });
  const items = [receipt(named), receipt(reply), receipt(mine), receipt(elsewhere),
    { ...receipt(otherReply), threadId: named.id }, { ...receipt(head), id: data.agents[0].id }];
  const change = { channel: 'release', threadId: null, target: reviewer.path };
  const changes = [{ ...change, at: named.createdAt - 60000, enabled: true },
    { ...change, at: mine.createdAt + 1000, enabled: false }];
  await inbox({ items, changes, partial: true, unconfirmed: [
    { at: mine.createdAt + 2000, subscribe: false, unsubscribe: true }
  ] });
  await until(() => matches(named, reply), 'Match receipt, discussion and active snapshot before showing messages');
  input('#notice-kind', 'named');
  check(matches(named), 'Named notifications');
  input('#notice-kind', 'subscription');
  check(matches(reply) && $('.post').textContent.includes(head.text), 'Subscription notifications with post context');
  input('#notice-kind', '');
  click('#mode-posts');
  click('#mode-inbox');
  await new Promise(requestAnimationFrame);
  check(matches(named, reply) && !pending.length, 'Reopening an inbox should reuse the successful read');
}

async function timelineChecks() {
  click('#show-tree');
  click(agent(6) + ' .inspect');
  click('#view-timeline');
  const rows = '#timeline-list > article';
  await until(() => visible(rows), 'Missing agent timeline');
  const sequence = [...frame.contentDocument.querySelectorAll(rows)].map(row => row.dataset.kind);
  if (sequence[0] === 'unconfirmed') sequence.reverse();
  check(sequence.join() === 'subscribe,notice,notice,post,unsubscribe,unconfirmed', 'Unexpected history: ' + sequence.join());
  input('#timeline-kind', 'unsubscribe');
  check(count(rows) === 1, 'Unconfirmed requests must not count as recorded changes');
  input('#timeline-kind', 'mention');
  check(count(rows) === 1 && visible(rows + '[data-mentioned=true]'), 'Timeline should distinguish named notifications');
  input('#timeline-kind', '');
  input('#timeline-agent', '');
  check(count(rows + '[data-kind=channel]') === 1 && count(rows + '[data-kind=reply]') === 2,
    'All-agent timeline should include channel creation and replies');
  input('#timeline-agent', data.agents[6].id);
  await new Promise(requestAnimationFrame);
  check(!pending.length, 'Timeline should reuse cached history without loading other agents');
}

async function batchChecks() {
  click('#show-timeline');
  const first = $('#timeline-list').textContent;
  input('#timeline-page', '1');
  check($('#timeline-list').textContent !== first, 'Paging through existing events');
  await new Promise(requestAnimationFrame);
  check(!pending.length, 'Opening the timeline must not scan histories');
  click('#load-timeline');
  const seen = new Set();
  for (let batch = 0; batch < 2; batch++) {
    await until(() => pending.length, 'Expected an activity batch');
    const { agentIds } = pending[0].params.arguments;
    agentIds.forEach(id => seen.add(id));
    check(agentIds.length === 16 && seen.size === (batch + 1) * 16, 'Duplicate or incorrectly sized activity batch');
    if (batch === 1) click('#stop-timeline');
    const results = agentIds.map(agentId => ({ agentId, partial: false, items: [], changes: [] }));
    await respond({ structuredContent: { results } },
      { rootId: data.roots[0].id, agentIds, through: data.capturedAt }, 'thread_tree_activity');
  }
  await new Promise(requestAnimationFrame);
  check(!pending.length, 'Stop should prevent the next activity batch');
}

async function verify(call) {
  const run = async (fn, ...args) => {
    const { exceptionDetails } = await call('Runtime.evaluate', {
      expression: `(${fn})(...${JSON.stringify(args)})`, awaitPromise: true, returnByValue: true
    });
    if (exceptionDetails) throw Error(exceptionDetails.exception?.description || exceptionDetails.text);
  };
  const screenshot = async name => {
    if (!output) return;
    await mkdir(output, { recursive: true });
    const { data } = await call('Page.captureScreenshot', { format: 'png' });
    await writeFile(join(output, name + '.png'), Buffer.from(data, 'base64'));
  };
  const open = async (width, height, data) => {
    await call('Emulation.setDeviceMetricsOverride', { width, height, deviceScaleFactor: 1, mobile: false });
    await run(host, panel, data);
    await run(initial);
  };

  const data = snapshot();
  await open(1200, 800, data);
  await screenshot('tree');
  await run(treeChecks);
  await screenshot('board');
  await run(boardChecks);

  // Split inside the first Chinese character so UTF-8 decoding must span chunks.
  const marker = '<b data-marker>更新</b>';
  data.capturedAt += 60000;
  data.roots[0].title += marker;
  data.roots.unshift({ ...data.roots[3], id: '00000005-1234-4567-8000-000000000000',
    title: '文档站点结构更新', updatedAt: data.capturedAt });
  data.board.posts[0].text += marker;
  const bytes = Buffer.from(JSON.stringify(data));
  const split = bytes.findIndex(byte => byte >= 128) + 1;
  const chunks = [bytes.subarray(0, split), bytes.subarray(split)].map(part => part.toString('base64'));
  await run(refreshChecks, chunks, marker);

  const sameName = snapshot();
  const original = sameName.board.posts.at(-1);
  original.authorId = sameName.agents[7].id;
  sameName.board.posts.push({ ...original, id: 'other', threadId: 'other', authorId: sameName.agents[0].id });
  await open(1200, 800, sameName);
  await run(authorChecks);

  const subscribed = snapshot();
  const reviewer = subscribed.agents[6];
  const [head, named, reply] = subscribed.board.posts;
  Object.assign(subscribed.board.channels[0], { author: '/root', createdAt: head.createdAt - 1000 });
  subscribed.board.subscriptions.push({ rootId: head.rootId, agentId: reviewer.id,
    channels: ['design'], threads: [head.id] });
  subscribed.board.optOuts = [{ rootId: head.rootId, agentId: reviewer.id, channels: ['release'], threads: [] }];
  named.notifiedPaths = [reviewer.path];
  reply.notifiedPaths = [];
  await open(1200, 800, subscribed);
  await run(subscriptionChecks);
  await screenshot('inbox');
  await run(timelineChecks);
  await screenshot('timeline');

  await open(320, 740, snapshot());
  await run(narrowChecks);
  await screenshot('narrow');
  await run(() => {
    click('#show-board');
    check(visible('.discussion') && frame.contentDocument.documentElement.scrollWidth <= frame.clientWidth,
      'Narrow Board does not fit');
    click('#back');
    check(visible('#threads') && !visible('#board-view'), 'Back to thread directory');
  });
  await open(1200, 800, snapshot(true));
  await run(largeChecks);
  await run(batchChecks);

  // Exercise an idle panel without making the test wait for wall-clock time.
  await run(() => {
    frame.contentWindow.dispatchEvent(new Event('focus'));
    frame.contentDocument.dispatchEvent(new Event('visibilitychange'));
    window.idle = new Promise(resolve => setTimeout(resolve, 300000));
  });
  await call('Emulation.setVirtualTimePolicy', { policy: 'advance', budget: 301000 });
  await run(async () => {
    await idle;
    check(!pending.length, 'Idle or refocused panel requested another snapshot');
  });
}

async function chromium() {
  const browser = [process.env.ProgramFiles, process.env['ProgramFiles(x86)'], process.env.LOCALAPPDATA]
    .filter(Boolean).flatMap(base => [join(base, 'Google/Chrome/Application/chrome.exe'),
      join(base, 'Microsoft/Edge/Application/msedge.exe')]).find(existsSync);
  if (!browser) throw Error('Install Chrome or Edge to run the panel checks.');
  const profile = await mkdtemp(join(tmpdir(), 'thread-tree-ui-'));
  const child = spawn(browser, ['--headless', '--disable-gpu', '--disable-background-networking',
    '--disable-extensions', '--no-first-run', '--no-default-browser-check', '--remote-debugging-port=0',
    '--user-data-dir=' + profile, 'about:blank'], { stdio: 'ignore', windowsHide: true });
  const exited = once(child, 'exit');
  let socket;
  try {
    const portFile = join(profile, 'DevToolsActivePort');
    const startup = AbortSignal.timeout(15000);
    while (!existsSync(portFile)) {
      if (child.exitCode !== null) throw Error('Browser exited at startup');
      await sleep(25, null, { signal: startup });
    }
    const port = readFileSync(portFile, 'utf8').split('\n')[0].trim();
    const response = await fetch(`http://127.0.0.1:${port}/json/list`, { signal: startup });
    const page = (await response.json()).find(target => target.type === 'page' && target.url === 'about:blank');
    socket = new WebSocket(page.webSocketDebuggerUrl);
    await once(socket, 'open', { signal: startup });
    let id = 0;
    await verify(async (method, params) => {
      socket.send(JSON.stringify({ id: ++id, method, params }));
      const signal = AbortSignal.timeout(10000);
      while (true) {
        const [message] = await once(socket, 'message', { signal });
        const reply = JSON.parse(message.data);
        if (reply.id !== id) continue;
        if (reply.error) throw Error(method + ': ' + reply.error.message);
        return reply.result;
      }
    });
  } finally {
    if (socket?.readyState === WebSocket.OPEN) {
      socket.send(JSON.stringify({ id: 0, method: 'Browser.close' }));
      await Promise.race([exited, sleep(3000, null, { ref: false })]);
      socket.close();
    }
    if (child.exitCode === null) child.kill();
    await exited;
    await rm(profile, { recursive: true, maxRetries: 10 });
  }
}

await chromium();
console.log('Thread Tree browser checks passed.');
