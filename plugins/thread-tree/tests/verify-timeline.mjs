export async function timelineChecks() {
  click('#show-tree');
  click(agent(6) + ' .inspect');
  click('#view-timeline');
  const rows = '#timeline-list > article';
  const [head, named, , , otherReply] = data.board.posts;
  const reviewer = data.agents[6];
  const direction = (from, to) => {
    const links = [...frame.contentDocument.querySelectorAll(rows + ' .timeline-action .timeline-locate')];
    check(links.length === 2 && links[0].textContent.includes(from) && links[1].textContent.includes(to),
      'Expected timeline participants in order ' + from + ' → ' + to);
    const selected = data.agents.find(node => node.id === $('#timeline-agent').value);
    check($(rows + ' .timeline-locate.selected')?.textContent.includes(selected.path), 'Highlight selected participant');
  };
  async function jump(kind, post, proof) {
    const row = `${rows}[data-kind="${kind}"]`;
    const target = `${row} .timeline-message[data-id="${post.id}"]`;
    const type = post.threadId === post.id ? '.post' : '.reply';
    click(kind === 'reply' ? row : target);
    await until(() => visible(type + `.selected[data-id="${post.id}"]`) && visible('#relations'),
      'Open the exact Board message for ' + kind);
    const expanded = '#relations .proof-toggle[aria-expanded=true]';
    if (proof) {
      const evidence = `#relations .proof-row[data-agent="${reviewer.id}"]`;
      check(count(expanded) === 1 && $(expanded).dataset.agent === reviewer.id &&
        visible(evidence) && $(evidence).textContent.includes(kind === 'notice' ? 'Board 通知' : 'read_thread'),
        'Show the recipient or reader’s evidence even when filtering by the author');
    } else check(!visible(expanded), 'Authors have no implicit delivery or retrieval evidence');
    click('#show-timeline');
    await until(() => visible(target) && frame.contentDocument.activeElement === $(target),
      'Restore focus on the originating ' + kind + ' event');
  }
  await until(() => visible(rows), 'Missing agent timeline');
  const sequence = [...frame.contentDocument.querySelectorAll(rows)].map(row => row.dataset.kind);
  if (sequence[0] === 'read') sequence.reverse();
  check(sequence.join() === 'subscribe,notice,notice,subscribe,read,read,post,unsubscribe,unconfirmed,read',
    'Unexpected history: ' + sequence.join());
  input('#timeline-kind', 'unsubscribe');
  check(count(rows) === 1, 'Unconfirmed requests must not count as recorded changes');
  input('#timeline-kind', 'mention');
  check(count(rows) === 1 && visible(rows + '[data-mentioned=true]'), 'Timeline should distinguish named notifications');
  direction(named.author, reviewer.path);
  input('#timeline-agent', data.agents[4].id);
  direction(named.author, reviewer.path);
  input('#timeline-channel', 'design');
  check(!visible(rows), 'A delivery in another channel should be excluded');
  input('#timeline-channel', 'release');
  input('#timeline-search', '接口');
  await jump('notice', named, true);
  check($('#timeline-channel').value === 'release' && $('#timeline-search').value === '接口' &&
    $('#timeline-kind').value === 'mention' && $('#timeline-agent').value === data.agents[4].id,
    'Returning from a notification should restore all timeline filters');
  click('#timeline-locate');
  await until(() => visible(agent(4) + '.located'), 'Locate the selected agent in the tree');
  click('#show-timeline');
  direction(named.author, reviewer.path);
  input('#timeline-channel', '');
  input('#timeline-search', '');
  input('#timeline-agent', data.agents[3].id);
  check(!visible(rows), 'Named agents without recorded delivery should have no notification event');
  input('#timeline-agent', reviewer.id);
  input('#timeline-kind', 'read');
  check(count(rows) === 3 && $(rows + '[data-partial=false]').textContent.includes(head.text)
    && $(rows + '[data-partial=true]').textContent.includes(otherReply.text), 'Full and partial retrieval events');
  input('#timeline-agent', data.agents[1].id);
  direction(reviewer.path, otherReply.author);
  await jump('read', otherReply, true);
  click(rows + ' .timeline-action .timeline-locate');
  await until(() => visible(agent(6) + '.located'), 'The reader link should locate the reader in the tree');
  click('#show-timeline');
  input('#timeline-kind', 'reply');
  direction(otherReply.author, head.author);
  await jump('reply', otherReply, false);
  input('#timeline-kind', 'subscribe');
  input('#timeline-agent', data.agents[2].id);
  direction(reviewer.path, data.agents[2].path);
  input('#timeline-kind', '');
  input('#timeline-agent', '');
  check(count(rows + '[data-kind=channel]') === 1 && count(rows + '[data-kind=reply]') === 2,
    'All-agent timeline should include channel creation and replies');
  input('#timeline-channel', 'design');
  click('#timeline-members .channel-members');
  click(`#timeline-members .member-list button.subscriber[data-agent="${data.agents[1].id}"]`);
  await until(() => visible('#board-mode') && $('#board-mode').value === 'related' &&
    visible(`.reply.match[data-id="${otherReply.id}"]`), 'Open a channel subscriber’s related messages');
  click('#show-timeline');
  input('#timeline-channel', '');
  input('#timeline-agent', data.agents[6].id);
  await new Promise(requestAnimationFrame);
  check(!pending.length, 'Timeline should reuse cached history without loading other agents');
}

export async function batchChecks() {
  click('#show-timeline');
  input('#timeline-channel', 'release');
  input('#timeline-kind', 'post');
  input('#timeline-search', '示例记录');
  const previousOrder = $('#timeline-order').textContent;
  click('#timeline-order');
  click('#timeline-current summary');
  input('#timeline-state-page', '1');
  const first = $('#timeline-list').textContent;
  input('#timeline-page', '1');
  check($('#timeline-list').textContent !== first, 'Paging through existing events');
  const feed = $('#timeline-feed');
  feed.scrollTop = 160;
  const scroll = feed.scrollTop;
  const id = $('#timeline-list .timeline-message').dataset.id;
  click('#timeline-list .timeline-message');
  await until(() => visible(`.post.selected[data-id="${id}"]`) && visible('#relations'),
    'Locate a discussion outside the first Board page');
  check($('.board-summary .board-pages select').selectedIndex > 0, 'Open the right discussion page');
  click('#show-timeline');
  await until(() => visible(`#timeline-list .timeline-message[data-id="${id}"]`), 'Return to the source page');
  check(visible('#timeline-state-page') && $('#timeline-state-page').value === '1' &&
    scroll > 0 && $('#timeline-feed').scrollTop === scroll, 'Preserve current state page and scroll position');
  check($('#timeline-page').value === '1' && $('#timeline-order').textContent !== previousOrder &&
    $('#timeline-channel').value === 'release' && $('#timeline-search').value === '示例记录' &&
    $('#timeline-kind').value === 'post', 'Preserve timeline page, sort and filters');
  const reply = data.board.posts.find(post => post.text === '讨论回复 0');
  input('#timeline-kind', 'reply');
  input('#timeline-search', reply.id);
  click(`#timeline-list .timeline-message[data-id="${reply.id}"]`);
  await until(() => visible(`.reply.selected[data-id="${reply.id}"]`) && visible('#relation-reply'),
    'Locate a reply outside the newest Board page');
  check($('.replies .board-pages select').value === '0', 'Open the earliest reply page');
  click('#show-timeline');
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
  await until(() => $('#timeline-status').textContent.includes('32/835'),
    'Count the final batch that completed after stopping the scan');
  check(!pending.length, 'Stop should prevent the next activity batch');
}
