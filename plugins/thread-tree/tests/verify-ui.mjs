// node plugins/thread-tree/tests/verify-ui.mjs [screenshot-directory]
import { spawn } from 'node:child_process';
import { once } from 'node:events';
import { existsSync, readFileSync } from 'node:fs';
import { mkdir, mkdtemp, rm, writeFile } from 'node:fs/promises';
import { tmpdir } from 'node:os';
import { join } from 'node:path';
import { setTimeout as sleep } from 'node:timers/promises';
import { batchChecks, timelineChecks } from './verify-timeline.mjs';

const output = process.argv[2];
const read = path => readFileSync(new URL('../' + path, import.meta.url), 'utf8');
const bundle = (...names) => names.map(name => read('panel/' + name)).join('\n');
const panel = read('panel/index.html')
  .replace('<!--VERSION-->', JSON.parse(read('.codex-plugin/plugin.json')).version)
  .replace('<!--STYLE-->', () => `<style>${bundle('style.css', 'board.css', 'relations.css', 'timeline.css')}</style>`)
  .replace('<!--SCRIPT-->', () => `<script>${bundle('filters.js', 'relations.js', 'board.js', 'timeline.js', 'app.js')}</script>`);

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
  if (large) {
    subscriptions[1].threads = Array.from({ length: 23 }, (_, i) => id(10000 + i));
    for (let i = 0; i < 26; i++)
      subscriptions.push({ rootId: id(1), agentId: id(100 + i), channels: ['release'], threads: [] });
  }
  return { capturedAt, roots, agents, board: { state: 'ok', channels, posts, subscriptions } };
}

// These functions run in the blank host page. Only the panel runs in the iframe.
function host(html, data, locale) {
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
        hostContext: { locale, theme: 'dark', displayMode: 'fullscreen' } });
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
    check(visible(selector) && !el.disabled, 'Cannot change ' + selector);
    el.value = value;
    check(el.value === value, 'Missing input option ' + value + ' for ' + selector);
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
  const matches = (...posts) => count('.discussion .match') === posts.length && posts.every(post => {
    const selector = `.match[data-id="${post.id}"]`;
    return visible(selector) && $(selector).textContent.includes(post.text);
  });
  const reachable = selector => {
    const node = $(selector);
    const { x, y, width, height } = node.getBoundingClientRect();
    check(width && height && x >= -1 && x + width <= frame.clientWidth + 1 &&
      node.contains(frame.contentDocument.elementFromPoint(x + width / 2, y + height / 2)),
      'Unreachable control ' + selector + ' at ' + frame.clientWidth + 'px');
  };
  Object.assign(window, { frame, data, pending, methods, $, visible, count, check, click, input,
    until, respond, thread, agent, matches, reachable });
  document.body.replaceChildren(frame);
  frame.srcdoc = html;
}

async function initial(locale) {
  await respond({ structuredContent: data });
  await until(() => visible(thread(0)), 'Missing thread directory');
  const handshake = methods.filter(m => ['ui/initialize', 'ui/notifications/initialized', 'tools/call'].includes(m));
  check(handshake.join() === 'ui/initialize,ui/notifications/initialized,tools/call', 'Unexpected startup sequence');
  check(frame.contentDocument.documentElement.lang === locale && $('#snapshot-time').textContent.trim()
    && /\p{Script=Han}/u.test($('#refresh').textContent) === locale.startsWith('zh'),
    'Missing locale or snapshot time');
  check(frame.contentWindow.getComputedStyle(frame.contentDocument.documentElement).colorScheme.includes('dark'),
    'The panel needs a dark color scheme');
}

function treeChecks() {
  check(visible('#tree') && count('#tree li[data-id]') === 8, 'Expected expanded root and seven agents');
  check($(thread(0)).ariaCurrent === 'true', 'Newest thread not selected');
  click('#with-agents');
  check(count('#threads button[data-id]') === 2, 'With-agents filter');
  const workspace = $('#workspace-detail').clientWidth;
  click('#toggle-directory');
  check(!visible('#threads') && $('#workspace-detail').clientWidth > workspace, 'Hide the thread directory');
  click('#toggle-directory');
  check($(thread(0)).ariaCurrent === 'true' && count('#threads button[data-id]') === 2,
    'Restoring the directory lost the thread selection or filter');
  click('#with-agents');
  for (const term of ['桌面', 'DESKTOP', data.roots[1].id]) {
    input('#thread-search', term);
    check(count('#threads button[data-id]') === 1 && visible(thread(1)), 'Directory search ' + term);
  }
  input('#thread-search', '');
  click(thread(2));
  check($('#tree-title').textContent.includes(data.roots[2].title) && !visible(agent(0)), 'Thread without agents');
  click(thread(0));
  click('#only-branches');
  check(count('#tree li[data-id]') === 4 && [0, 1, 4].every(i => visible(agent(i))),
    'Branches only should keep nested branches and hide leaves at every depth');
  check(visible(agent(0) + ' > .node .toggle') && !visible(agent(1) + ' > .node .toggle'),
    'Only branches with visible children should have a disclosure button');
  click('#only-branches');
  click(agent(0) + ' .toggle');
  check(!visible(agent(1)) && visible(agent(4)), 'Fold one branch');
  click('#collapse-all');
  check(count('#tree li[data-id]') === 4, 'Fold all except the first level');
  click('#show-levels');
  check(visible('#level-rows') && visible('#tree') && !visible('#levels:modal'), 'Inline level statistics');
  const levels = [...frame.contentDocument.querySelectorAll('#level-rows tr')].map(row =>
    [...row.cells].slice(1).map(cell => Number(cell.className === 'speakers' ? cell.childNodes[1].textContent : cell.textContent)));
  // Nodes, posting nodes, subscribed nodes, top-level posts, replies.
  check(JSON.stringify(levels) === JSON.stringify([[1,1,1,1,0], [3,3,1,2,1], [3,1,1,0,1], [1,0,1,0,0]]),
    'Level statistics across folded branches, including silent subscribers');
  click('#close-levels');
  for (const term of ['awaiter_tests', 'Luna', 'awaiter', data.agents[2].id]) {
    input('#agent-search', term);
    check([0, 1, 2].every(i => visible(agent(i))) && !visible(agent(3)), 'Search with ancestor chain ' + term);
    if (term === 'Luna' || term === data.agents[2].id)
      check($(agent(2) + '.matched > .node .related').textContent.includes(term), 'Hidden match ' + term);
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
  click('#locate-parent');
  check(!visible('#details') && visible(agent(1) + '.located'), 'Locate the immediate parent');
  click(agent(1) + ' .inspect');
  click('#close-details');
  click('#show-board');
  check(count('.discussion') === 3 && count('.reply') === 2 && $('.discussion').dataset.id === data.board.posts[0].id,
    'Only current thread discussions, with the most recently active discussion expanded');
  click('.discussion .toggle-replies');
  check(!visible('.reply') && $('.discussion .toggle-replies').ariaExpanded === 'false', 'Collapse the discussion');
  click('.discussion .toggle-replies');
  check(count('.reply') === 2, 'Expand the discussion');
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
  check(visible('#clear-author') && $('#board-mode').value === 'posts' && !$('#board-search').value &&
    matches(data.board.posts[4]), 'Tree to Board author filter');
  click('#clear-author');
  check(count('.discussion') === 3, 'Clear author filter');
  click('#show-tree');
  click('#collapse-all');
  click('#show-board');
  input('#board-search', '滚动位置');
  click('.reply.match button.author');
  check($('#board-mode').value === 'related' && matches(data.board.posts[4]) && visible('#retry-inbox'),
    'Author should open related messages and offer to load history');
  click('#locate-agent');
  await until(() => visible(agent(1) + '.located'), 'Board to tree should reveal the matching agent');
  click(thread(1));
  click('#show-board');
  check(count('.discussion') === 1 && visible('.discussion span.author') && !visible('.discussion button.author'),
    'Ambiguous authors cannot identify an agent');
  click('#show-levels');
  check(/\b1\b/.test($('#unassigned').textContent), 'An unmatched author must be called out');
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
  click(agent(0) + ' .inspect');
  check(visible('#details:modal'), 'Inspect a node while refreshing');
  await respond({ structuredContent: { chunk: chunks[0], continuation: 'next' } });
  await respond({ structuredContent: { chunk: chunks[1], continuation: null } }, { continuation: 'next' });
  await until(() => !$('#refresh').disabled && !visible('#error'), 'Refresh did not recover');
  check(!visible('#details'), 'Refresh must close details bound to an old snapshot');
  check($('#tree-title').textContent.includes(marker) && !$('[data-marker]'), 'Chunked title must display as plain text');
  check($('#snapshot-time').textContent !== before && $('#thread-search').value === '文档'
    && $(thread(0)).ariaCurrent === 'true' && !visible(agent(1)),
    'Refresh lost selection, directory filter or folded branches');
  click('#show-board');
  check($('.discussion').textContent.includes(marker) && !$('[data-marker]'), 'Post must display as plain text');
  check(methods.filter(m => m === 'tools/call').length === 4, 'Extra snapshot requests');

  data.board = { state: 'unavailable', channels: [], posts: [] };
  click('#show-levels');
  check(visible('#level-rows'), 'Show statistics before refreshing');
  click('#refresh');
  await respond({ structuredContent: data });
  await until(() => visible('.board-notice') && !visible('.discussion'), 'Unavailable Board should replace stale posts');
  check(!visible('#level-rows') && $('#show-levels').disabled, 'Unavailable Board must clear previous statistics');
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
  check(frame.contentDocument.documentElement.scrollWidth <= frame.clientWidth &&
    $('#tree-scroll').scrollWidth <= $('#tree-scroll').clientWidth + 1, 'Narrow tree has horizontal overflow');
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
  check(!visible(agent(2)) && $('#page').value === '0' && $('#only-branches').checked,
    'Clearing search should restore the page and branch filter');
  click('#show-board');
  check(count('.discussion') === 20, 'Expected first page of discussions');
  const first = $('.discussion').dataset.id;
  check(count('.reply') === 20 && $('.replies').textContent.includes('讨论回复 41'), 'Show newest replies first');
  input('.replies .board-pages select', '0');
  check(count('.reply') === 2 && $('.replies').textContent.includes('讨论回复 0'), 'Earliest reply page');
  input('.board-summary .board-pages select', '1');
  check($('.discussion').dataset.id !== first && count('.discussion') === 20, 'Page two of discussions');
  input('#board-search', '滚动位置');
  click('.reply.match button.author');
  click('#locate-agent');
  await until(() => visible(agent(1) + '.located'), 'Off-page author not revealed');
  check($('#page').value === '14' && $('#next').disabled, 'Locate should open the last page');
  click(agent(0) + ' > .node .subscriptions');
  check(count('.subscription-link') === 20, 'Page one of subscription targets');
  input('.board-summary .board-pages select', '1');
  check(count('.subscription-link') === 4, 'Remaining subscription targets');
  click('#locate-agent');
  click(agent(0) + ' > .node .focus-branch');
  click('#whole-tree');
  check($('#page').value === '14' && visible(agent(0) + '.located'), 'Return to the original branch and page');
  check(methods.filter(m => m === 'tools/call').length === 1, 'Paging must be local');
}

async function authorChecks() {
  click(thread(1));
  click('#show-board');
  input('#board-search', '已验证');
  check(count('.post') === 2 && count('.post button.author') === 1, 'Only the author in this tree can be linked');
  click('.post:has(button.author) .show-relations');
  const unknown = '.relation-row[data-path]:not([data-agent])';
  check(count(unknown) === 1 && $(unknown).textContent.includes(data.agents[8].path) && !visible(unknown + ' button'),
    'Ambiguous recipients must stay unlinked even when an author ID is known');
  click('#close-relations');
  click('.post button.author');
  check($('#board-mode').value === 'related' && matches(data.board.posts[5]), 'Resolve author independently of names');
  click('#locate-agent');
  check(visible(agent(7) + '.located') && !visible(agent(8) + ' .posts'), 'Author ID resolves duplicate paths');
  click(agent(7) + ' .posts');
  check(count('.discussion') === 1, 'Author filter must exclude different authors at the same path');
  click('#show-tree');
  click(agent(8) + ' .inspect');
  click('#view-read');
  const { rootId, id, threadId } = data.board.posts.find(post => post.authorId === data.agents[7].id);
  const agentId = data.agents[8].id;
  const items = [{ id, threadId, receivedAt: data.capturedAt - 2000 }];
  const reads = [{ id, threadId, at: data.capturedAt - 1000, source: 'post', partial: false }];
  await respond({ structuredContent: { results: [{ agentId, partial: false, items, changes: [], reads }] } },
    { rootId, agentIds: [agentId], through: data.capturedAt }, 'thread_tree_activity');
  await until(() => visible(`.post.match[data-id="${id}"]`), 'Reading a post by a different agent with the same path');
  input('#board-mode', 'mentioned');
  check(matches(), 'A shared path cannot establish that a particular agent was named');
  input('#board-mode', 'inbox');
  input('#notice-kind', 'named');
  check(matches(), 'Ambiguous paths cannot establish the reason for a delivery');
  input('#notice-kind', 'unknown');
  check(matches(data.board.posts[5]), 'Keep the recorded delivery despite the ambiguous name');
  input('#board-mode', 'related');
  check(matches(data.board.posts[5]), 'Use retrieval evidence without inferring other messages by name');
}

function replyOnlyChecks() {
  const [head, reply] = data.board.posts;
  const one = () => matches(reply) && $('.post.context').textContent.includes(head.text) &&
    $('.board-summary [role=status]').textContent.match(/\d+/g).join() === '1,1' &&
    parseInt($('.topic-count').textContent, 10) === 1;
  click(agent(6) + ' .related');
  input('#board-mode', 'mentioned');
  check(one(), 'A reply mention counts even when the original post has no recipient data');
  input('#board-mode', 'subscriptions');
  input('#subscription-target', '');
  check(one(), 'Following a discussion counts its reply even when nobody follows the channel');
}

async function subscriptionChecks() {
  const [head, named, reply, mine, otherReply, elsewhere] = data.board.posts;
  const reviewer = data.agents[6];
  const open = mode => {
    click(agent(6) + ' .inspect');
    click('#view-' + mode);
  };
  const row = node => `.relation-row[data-agent="${node.id}"]`;
  function relations(post, coverage) {
    click(`.match[data-id="${post.id}"] .show-relations`);
    check(visible('#relations') && $('#relation-sent').textContent.includes(post.author), 'Message sender');
    check($('#relations').dataset.coverage === coverage, 'Incomplete activity should be labelled');
  }
  const channel = '[data-target="c:design"]';
  const discussion = `[data-target="t:${head.id}"]`;
  const targets = () => $('#subscription-target').value === 'targets' && !visible('.discussion') &&
    count('.subscription-list .subscription-link') === 2 &&
    visible('.subscription-link' + channel) && visible('.subscription-link' + discussion);
  click(agent(6) + ' .related');
  check($('#board-mode').value === 'related' && matches(mine, named) && visible('#retry-inbox'),
    'Agent names combine sent messages and direct mentions before a history read');
  input('#board-mode', 'mentioned');
  check(matches(named), 'A named message is available without a delivery record');
  click('#show-tree');
  open('posts');
  check(matches(mine), 'Node details should show only this agent’s own posts');
  click('#show-tree');
  open('subscriptions');
  check(targets(), 'List current subscription destinations separately from their message history');
  input('#subscription-target', 'c:design');
  check(matches(head) && !visible('.reply'), 'A channel subscription covers top-level posts only');
  relations(head, 'none');
  check(/0\s*\/\s*8/.test($('#relation-coverage').textContent) && !visible(row(reviewer)),
    'Current subscriptions alone are no evidence of delivery or retrieval');
  click('#close-relations');
  input('#subscription-target', 't:' + head.id);
  check(matches(reply, otherReply) && $('.post').textContent.includes(head.text), 'Thread subscription lost reply context');
  input('#subscription-target', '');
  check(matches(head, reply, otherReply), 'All current subscription history');
  click('#show-tree');
  click(agent(6) + ' .subscriptions');
  check(targets(), 'Tree count should open current subscription targets');
  click('.subscription-link' + channel);
  check($('#channel-filter').value === 'design' && !visible('#clear-author') &&
    visible('.channel-members[aria-expanded=true]') && count('.member-list button.subscriber') === 5 &&
    [reviewer, data.agents[2]].every(node => $('.member-list').textContent.includes(node.path)),
    'Channel destination should reveal its current subscribers, including silent agents');
  click('.discussion-members' + discussion);
  check(!visible('.channel-members[aria-expanded=true]') && count('.member-list button.subscriber') === 1 &&
    $('.member-list').textContent.includes(reviewer.path), 'Discussion followers are independent of the channel');
  click('.member-list button.subscriber');
  check($('#board-mode').value === 'related' && matches(mine, named), 'Select a subscriber to see their messages');
  input('#board-mode', 'subscriptions');
  click('.subscription-link' + discussion);
  check(visible('.discussion-members[aria-expanded=true]') && count('.member-list button.subscriber') === 1 &&
    count('.reply') === 2, 'Discussion destination should open the conversation and its members');
  await new Promise(requestAnimationFrame);
  check(!pending.length, 'Inspecting subscriptions and mentions must not read notification history');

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
    { channel: 'design', threadId: null, target: data.agents[2].path, at: reply.createdAt + 2000, enabled: true },
    { ...change, at: mine.createdAt + 1000, enabled: false }];
  const reads = [
    { id: head.id, threadId: head.id, source: 'thread', partial: true, at: mine.createdAt - 2000 },
    { id: head.id, threadId: head.id, source: 'post', partial: false, at: mine.createdAt - 1000 },
    { id: otherReply.id, threadId: head.id, source: 'thread', partial: true, at: otherReply.createdAt + 1000 },
    { id: named.id, threadId: head.id, source: 'thread', partial: true, at: mine.createdAt },
  ];
  await inbox({ items, changes, reads, partial: true, unconfirmed: [
    { at: mine.createdAt + 2000, subscribe: false, unsubscribe: true }
  ] });
  await until(() => matches(named, reply), 'Match receipt, discussion and active snapshot before showing messages');
  input('#notice-kind', 'named');
  check(matches(named), 'Named notifications');
  relations(named, 'partial');
  const mentionedOnly = data.agents[3];
  check([reviewer, mentionedOnly].every(node => $(row(node) + ' .relation-named').textContent === '是') &&
    visible(row(reviewer) + ' .relation-delivered time') && !visible(row(mentionedOnly) + ' .relation-delivered time') &&
    !visible('.relation-read time') && /1\s*\/\s*8/.test($('#relation-coverage').textContent),
    'Naming a recipient does not establish delivery or retrieval');
  click(row(reviewer) + ' .proof-toggle');
  check(count('.proof-event') === 2, 'Keep naming and notification events separate');
  click(row(mentionedOnly) + ' .proof-toggle');
  check(count('.proof-row') === 1 && count('.proof-event') === 1 && $(row(reviewer) + ' .proof-toggle').ariaExpanded === 'false',
    'Opening a second agent should replace the evidence row');
  click('#close-relations');
  input('#notice-kind', 'subscription');
  check(matches(reply) && $('.post').textContent.includes(head.text), 'Subscription notifications with post context');
  input('#notice-kind', '');
  input('#board-mode', 'read');
  check(matches(head, otherReply), 'Retrieval requires a matching message and discussion ID');
  relations(head, 'partial');
  click(row(reviewer) + ' .proof-toggle');
  const mixed = $('.proof-counts').textContent;
  check(mixed.includes('完整消息 1 次') && mixed.includes('预览或片段 1 次'), 'Keep full and partial reads distinct');
  check(count('.proof-event') === 2 && ['read_post', 'read_thread'].every(tool => $('.proof-row').textContent.includes(tool)),
    'Keep the individual Board tool records');
  click('#close-relations');
  relations(otherReply, 'partial');
  check($('#relation-reply').textContent.includes(head.text), 'Reply relationships should identify the original post');
  check(visible(row(reviewer) + ' .relation-read time') && !visible('.relation-delivered time'),
    'A reply can be retrieved without a delivery');
  click(row(reviewer) + ' .proof-toggle');
  click('.proof-agent');
  check(!visible('#relations') && $('#board-mode').value === 'related' && matches(head, named, reply, mine, otherReply),
    'Related messages should include cached reads and deliveries once each');
  input('#board-mode', 'inbox');
  await new Promise(requestAnimationFrame);
  check(matches(named, reply) && !pending.length, 'Reopening an inbox should reuse the successful read');
}

async function openEvidence() {
  const [, named, , mine] = data.board.posts;
  const agentId = data.agents[6].id;
  click(thread(0));
  click(agent(6) + ' .related');
  check(matches(named, mine), 'Related messages before loading records');
  click('#retry-inbox');
  const record = { id: named.id, threadId: named.threadId };
  const post = `.post[data-id="${named.id}"]`;
  click(post + ' .show-relations');
  check(visible('#relations[data-coverage=none]'), 'Details during a manual read must not claim evidence');
  click(`.proof-toggle[data-agent="${agentId}"]`);
  const items = [{ ...record, receivedAt: named.createdAt + 1000 }];
  const reads = [{ ...record, at: named.createdAt + 2000, source: 'post', partial: false }];
  await respond({ structuredContent: { results: [{ agentId, items, reads, changes: [], partial: false }] } },
    { rootId: named.rootId, agentIds: [agentId], through: data.capturedAt }, 'thread_tree_activity');
  await until(() => ['mentioned', 'read', 'inbox'].every(key =>
    $(post + ' .receipt')?.textContent.includes($(`#board-mode option[value="${key}"]`).textContent)),
    'A manual history read should add delivery and retrieval to the mention');
  check(matches(named, mine), 'Count a message matching three criteria only once');
  await until(() => visible('.board-work.paired > #relations'), 'Wide Board should place details beside messages');
  check(visible(post + '.selected .show-relations[aria-expanded=true]') &&
    $('.board-feed').getBoundingClientRect().right <= $('#relations').getBoundingClientRect().left + 1,
    'The side panel should keep the highlighted message visible');
  check(count('.proof-event') === 3 && count('.relation-data th') === 4 && !visible('#relations:modal'),
    'A single message can be named, delivered and retrieved by one agent');
  reachable('#close-relations');
}

async function narrowEvidence() {
  await until(() => visible('.post.selected > #relations'), 'Narrow details must follow their message inline');
  check(count('.proof-event') === 3 && !visible('.board-work.paired') &&
    ['#relations', '.board-feed'].every(id => $(id).scrollWidth <= $(id).clientWidth + 1),
    'Moving the details should preserve evidence without horizontal overflow');
  const root = frame.contentDocument.documentElement;
  check(root.scrollHeight <= root.clientHeight + 1, 'Inline details must not create a second page scrollbar');
  $('#close-relations').scrollIntoView({ block: 'start' });
  reachable('#close-relations');
}

async function coverageChecks() {
  await until(() => visible('.board-work.paired > #relations'), 'Reattach the side panel when space returns');
  check(count('.proof-event') === 3, 'The proof should survive both layout changes');
  click('#relation-timeline');
  check(visible('#timeline-view') && !$('#timeline-agent').value, 'Open the thread-wide timeline');
  click('#load-timeline');
  await until(() => pending.length, 'Load the remaining histories explicitly');
  const { agentIds } = pending[0].params.arguments;
  check(new Set(agentIds).size === 7 && !agentIds.includes(data.agents[6].id), 'Do not reload cached histories');
  const results = agentIds.map(agentId => ({ agentId, items: [], reads: [], changes: [], partial: false }));
  // The outstanding batch can still finish after the user switches back.
  click('#show-board');
  await respond({ structuredContent: { results } },
    { rootId: data.roots[0].id, agentIds, through: data.capturedAt }, 'thread_tree_activity');
  await until(() => visible('#relations[data-coverage=complete]'), 'Open details should reflect completed timeline reads');
  check(/8\s*\/\s*8/.test($('#relation-coverage').textContent) && count('.proof-event') === 3,
    'Updating coverage must keep the open evidence');
  const trigger = $('.selected .show-relations');
  $('#close-relations').dispatchEvent(new KeyboardEvent('keydown', { key: 'Escape', bubbles: true }));
  check(!visible('#relations') && trigger.ariaExpanded === 'false' && frame.contentDocument.activeElement === trigger,
    'Escape should return focus to the message');
  click('#refresh');
  await respond({ structuredContent: { ...data, capturedAt: data.capturedAt + 60000 } });
  await until(() => !$('#refresh').disabled, 'Refresh after history loading');
  click('#show-tree');
  click(agent(6) + ' .related');
  click(`.post[data-id="${data.board.posts[1].id}"] .show-relations`);
  check(visible('#relations[data-coverage=none]') && !visible('.relation-read time') && !pending.length,
    'Refresh should discard the old evidence and require a new explicit read');
}

async function filterHelpChecks() {
  const doc = frame.contentDocument;
  const locale = doc.documentElement.lang;
  const chinese = locale.startsWith('zh');
  const hint = view => $('#' + view + '-hint .hint-text').textContent.trim();
  const describes = selector => {
    const text = $(selector).getAttribute('aria-description');
    return text && hint('board').includes(text);
  };
  function placement(view, control, feed) {
    const bar = $('#' + view + '-hint');
    const box = bar.getBoundingClientRect();
    check(box.height && box.top >= $(control).getBoundingClientRect().bottom - 1 &&
      box.bottom <= $(feed).getBoundingClientRect().top + 1 && $(feed).clientHeight && !$(feed).contains(bar),
      view + ' hint should stay between the controls and the scrolling results');
    check(hint(view) && /\p{Script=Han}/u.test(hint(view)) === chinese, view + ' hint locale');
  }

  if (!visible('#tree')) click(thread(0));
  reachable('#tree-help');
  check($('#agent-search').getAttribute('aria-description'), 'Missing agent search help');
  click('#show-board');
  placement('board', '#board-search', '.board-feed');
  const overview = hint('board');
  click('#show-tree');
  click(agent(6) + ' .subscriptions');
  placement('board', '#subscription-target', '.board-feed');
  for (const id of ['#board-mode', '#locate-agent', '#clear-author', '#subscription-target', '#board-help']) reachable(id);
  input('#subscription-target', '');
  doc.activeElement.blur();
  const active = hint('board');
  const results = messages => {
    const counts = $('.board-summary [role=status]').textContent.match(/\d+/g);
    return count('.discussion .match') === messages && counts.join() === (chinese ? [1, messages] : [messages, 1]).join();
  };
  const unchanged = () => $('#board-mode').value === 'subscriptions' && results(3);
  check(active !== overview && describes('#subscription-target') && unchanged(), 'Subscription hint and results');
  const point = type => $('#channel-filter').dispatchEvent(new PointerEvent(type, { bubbles: true, pointerType: 'mouse' }));
  point('pointerover');
  const channel = hint('board');
  check(describes('#channel-filter') && channel !== active && unchanged(), 'Hover should preview channel help');
  point('pointerout');
  check(hint('board') === active, 'Hover preview did not restore the selected hint');
  $('#board-search').focus();
  check(describes('#board-search') && hint('board') !== active && unchanged(), 'Keyboard should preview search help');
  $('#board-search').blur();
  check(hint('board') === active, 'Blur did not restore the selected hint');
  input('#board-mode', 'posts');
  check(hint('board') !== active && results(1), 'Sent filter should update the hint and results');
  input('#board-mode', 'subscriptions');
  input('#subscription-target', '');
  doc.activeElement.blur();

  click('#board-help');
  check(visible('#filter-guide:modal'), 'Expected a modal filter guide');
  reachable('#guide-language');
  const language = chinese ? 'en' : 'zh-CN';
  const hintLanguage = () => $('#board-hint .hint-text').lang;
  const label = $('#board-mode').selectedOptions[0].textContent;
  click('#guide-language');
  check($('#guide-content').lang === language && $('#guide-content').innerText.includes(label)
    && /\p{Script=Han}/u.test($('#guide-content dd').textContent) !== chinese,
    'Guide explanations should switch language and retain the panel labels');
  reachable('#close-guide');
  click('#close-guide');
  const translated = hint('board');
  check(!visible('#filter-guide') && doc.documentElement.lang === locale && $('#board-mode').selectedOptions[0].textContent === label
    && hintLanguage() === language && translated !== active && unchanged(), 'Only explanations should switch language');
  point('pointerover');
  check(hintLanguage() === language && ![translated, channel].includes(hint('board')) && unchanged(), 'Translated preview');
  point('pointerout');
  check(hint('board') === translated, 'Preview should restore the translated explanation');
  click('#board-help');
  click('#guide-language');
  click('#close-guide');
  check(hint('board') === active && unchanged(), 'Restore original help language');

  reachable('#show-timeline');
  click('#show-timeline');
  placement('timeline', '#timeline-search', '#timeline-feed');
  const all = hint('timeline');
  input('#timeline-kind', 'reply');
  check(hint('timeline') !== all && count('#timeline-list > article') === 2
    && parseInt($('#timeline-summary').textContent, 10) === 2, 'Timeline reply filter');
  await new Promise(requestAnimationFrame);
  check(!pending.length, 'Filter help triggered an extra tool call');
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
    await run(() => new Promise(resolve => requestAnimationFrame(() => requestAnimationFrame(resolve))));
    const { data } = await call('Page.captureScreenshot', { format: 'png' });
    await writeFile(join(output, name + '.png'), Buffer.from(data, 'base64'));
  };
  const resize = (width, height) =>
    call('Emulation.setDeviceMetricsOverride', { width, height, deviceScaleFactor: 1, mobile: false });
  const open = async (width, height, data, locale = 'zh-CN') => {
    await resize(width, height);
    await run(host, panel, data, locale);
    await run(initial, locale);
  };

  // Headless tabs can change activeElement without firing focusin until the tab has focus.
  await call('Emulation.setFocusEmulationEnabled', { enabled: true });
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
  original.notifiedPaths = [original.author];
  sameName.board.posts.push({ ...original, id: 'other', threadId: 'other', authorId: sameName.agents[0].id });
  await open(1200, 800, sameName);
  await run(authorChecks);

  const replyOnly = snapshot();
  const posts = replyOnly.board.posts;
  replyOnly.board.posts = [posts[0], posts[2]];
  posts[2].notifiedPaths = [replyOnly.agents[6].path];
  replyOnly.board.subscriptions = [{ rootId: posts[0].rootId, agentId: replyOnly.agents[6].id,
    channels: [], threads: [posts[0].id] }];
  await open(1200, 800, replyOnly);
  await run(replyOnlyChecks);

  const subscribed = snapshot();
  const reviewer = subscribed.agents[6];
  const [head, named, reply] = subscribed.board.posts;
  Object.assign(subscribed.board.channels[0], { author: '/root', createdAt: head.createdAt - 1000 });
  subscribed.board.subscriptions.push({ rootId: head.rootId, agentId: reviewer.id,
    channels: ['design'], threads: [head.id] });
  subscribed.board.optOuts = [{ rootId: head.rootId, agentId: reviewer.id, channels: ['release'], threads: [] }];
  named.notifiedPaths = [reviewer.path, subscribed.agents[3].path];
  reply.notifiedPaths = [];
  await open(1200, 800, subscribed);
  await run(subscriptionChecks);
  await screenshot('inbox');
  await run(timelineChecks);
  await screenshot('timeline');

  await open(1500, 880, subscribed, 'en-US');
  await run(openEvidence);
  await screenshot('relations');
  await resize(320, 740);
  await run(narrowEvidence);
  await screenshot('relations-narrow');
  await resize(1500, 880);
  await run(coverageChecks);

  for (const [width, locale] of [[1200, 'en-US'], [320, 'zh-CN'], [320, 'en-US']]) {
    await open(width, 740, subscribed, locale);
    await run(filterHelpChecks);
  }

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
  const compact = snapshot();
  compact.roots[0].title = '重构文档站的全文搜索并检查窄窗口中所有层级的显示与键盘导航';
  await open(320, 430, compact);
  await run(narrowChecks);
  await run(() => check($('#tree-scroll').clientHeight >= 82, 'Short panels must fit at least two tree rows'));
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
