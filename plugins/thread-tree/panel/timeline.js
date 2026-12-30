function createTimeline(container, t, locate, loadActivity) {
  function el(tag, id = "", text = "") {
    const item = document.createElement(tag);
    if (id) item.id = id;
    item.textContent = text;
    return item;
  }
  const labels = {
    channel: t("Created channel", "创建频道"), post: t("Post", "发言"), reply: t("Reply", "回复"),
    subscribe: t("Subscribe", "订阅"), unsubscribe: t("Unsubscribe", "取消订阅"),
    notice: t("Notification", "收到通知"), mention: t("Named notification", "点名通知"),
    unconfirmed: t("Unconfirmed request", "未确认请求"),
  };
  const tools = el("div", "timeline-tools");
  const agent = el("select", "timeline-agent");
  agent.setAttribute("aria-label", t("Agent", "节点"));
  const kind = el("select", "timeline-kind");
  kind.setAttribute("aria-label", t("Event type", "事件类型"));
  kind.add(new Option(t("All events", "全部事件"), ""));
  for (const [key, label] of Object.entries(labels)) kind.add(new Option(label, key));
  const search = el("input", "timeline-search");
  search.type = "search";
  search.maxLength = 256;
  search.placeholder = t("Message, channel, path or ID", "消息、频道、路径或 ID");
  search.setAttribute("aria-label", search.placeholder);
  tools.append(agent, kind, search);

  const actions = el("div", "timeline-actions");
  const status = el("span", "timeline-status");
  status.setAttribute("role", "status");
  const one = el("button", "load-agent", t("Load selected", "读取所选节点"));
  const all = el("button", "load-timeline");
  const cancel = el("button", "stop-timeline", t("Stop", "停止读取"));
  actions.append(status, one, all, cancel);
  const feed = el("div", "timeline-feed");
  const current = el("details", "timeline-current");
  const legend = el("summary");
  current.append(legend, el("p", "", t(
    "Current subscriptions include automatic ones. The timeline uses recorded results for subscription actions. Notifications link previews to full Board messages. Named recipients may also be subscribed. Delivery does not establish that a message was read.",
    "当前订阅包含自动订阅。订阅和退订时间取自操作结果记录。通知预览对应的 Board 全文显示在下方，被点名者也可能同时订阅。收到通知不代表已读。")));
  const states = el("div", "timeline-states");
  const bar = el("div", "timeline-bar");
  const summary = el("span", "timeline-summary");
  const order = el("button", "timeline-order");
  const list = el("div", "timeline-list");
  bar.append(summary, order);
  feed.append(actions, current, bar, list);
  container.append(tools, feed);

  let data, run, error, events, posts;
  let newest = true, unmatched = 0;
  const failed = new Set();
  const date = new Intl.DateTimeFormat(t("en", "zh-CN"), {dateStyle: "short", timeStyle: "medium", hour12: false});

  function pages(parent, host, id, build) {
    const controls = el("div");
    controls.className = "timeline-pages";
    const prev = el("button", "", "‹"), next = el("button", "", "›"), select = el("select", id);
    prev.setAttribute("aria-label", t("Previous page", "上一页"));
    next.setAttribute("aria-label", t("Next page", "下一页"));
    select.setAttribute("aria-label", host === list ? t("Event page", "事件页码") : t("Status page", "状态页码"));
    controls.append(prev, select, next);
    parent.append(controls);
    let rows;
    function display(index) {
      select.selectedIndex = index;
      prev.disabled = index === 0;
      next.disabled = index === select.length - 1;
      host.replaceChildren(...rows.slice(index * 25, index * 25 + 25).map(build));
      feed.scrollTop = 0;
    }
    prev.onclick = () => display(select.selectedIndex - 1);
    next.onclick = () => display(select.selectedIndex + 1);
    select.onchange = () => display(select.selectedIndex);
    return items => {
      rows = items;
      const count = Math.ceil(items.length / 25);
      controls.hidden = count < 2;
      if (count !== select.length) select.replaceChildren(...Array.from({length: count},
        (_, i) => new Option((i + 1) + " / " + count, i)));
      display(0);
    };
  }
  const showEvents = pages(bar, list, "timeline-page", eventRow);
  const showStates = pages(current, states, "timeline-state-page", stateRow);
  current.append(states);

  function person(nodeId, path) {
    if (!nodeId) return el("span", "", path || t("Unknown agent", "节点未知"));
    const button = el("button", "", path);
    button.className = "timeline-locate";
    button.title = t("Locate in agent tree", "在派发树中定位") + " · " + nodeId;
    button.onclick = () => locate(nodeId);
    return button;
  }

  function topic(id) {
    const title = posts.get(id)?.text;
    const line = el("small", "", t("Discussion · ", "讨论 · ") + (title ? title.slice(0, 90) +
      (title.length > 90 ? "…" : "") : id));
    line.title = id;
    return line;
  }

  function stateRow({node, following, channel, threadId}) {
    const row = el("div");
    row.append(person(node.id, node.titleForBoard),
      following ? t(" following ", " 已订阅 ") : t(" opted out of ", " 已退出 "),
      threadId ? topic(threadId) : "#" + channel);
    return row;
  }

  function showCurrent() {
    const rows = [];
    function collect(source, following) {
      for (const [id, item] of source || []) {
        const node = data.nodes.get(id);
        if (!node || (agent.value && agent.value !== id)) continue;
        for (const channel of item.channels) rows.push({node, following, channel});
        for (const threadId of item.threads) rows.push({node, following, threadId});
      }
    }
    collect(data.subscriptions, true);
    const before = rows.length;
    const subs = data.subscriptions ? before : "—";
    collect(data.optOuts, false);
    const outs = data.optOuts ? rows.length - before : "—";
    legend.textContent = t(`Current state · Following ${subs} · Opted out ${outs} · No timestamps`,
      `当前状态 · 订阅 ${subs} · 已退出 ${outs}（无操作时间）`);
    showStates(rows);
    if (!data.subscriptions || !data.optOuts) states.prepend(el("p", "",
      t("A dash means the current state is unavailable.", "破折号表示相应的当前状态不可用。")));
  }

  function eventRow(event) {
    const {kind, at, channel, nodeId, actor, target, targetId, post, notice, threadId, text} = event;
    const row = el("article");
    row.dataset.kind = kind;
    const meta = el("div");
    const time = el("time", "", date.format(at));
    time.dateTime = time.title = new Date(at).toISOString();
    let label = labels[kind];
    if (notice) {
      row.dataset.mentioned = String(notice === "named");
      label = notice === "named" ? labels.mention : notice === "subscription"
        ? t("Subscription notification", "订阅通知") : t("Notification · Unknown reason", "通知 · 原因未知");
    }
    if (target) label = kind === "subscribe" ? t("Delegated subscription", "代订阅") : t("Delegated unsubscribe", "代退订");
    meta.append(el("strong", "", label), person(nodeId, actor));
    if (target) meta.append("→", person(targetId, target));
    if (notice) meta.append("←", person(post.nodeId, post.author));
    if (channel) meta.append(el("span", "", "#" + channel));
    if (post?.silent) meta.append(t("Silent", "静默追加"));
    meta.append(time);
    row.append(meta);
    if (threadId && threadId !== post?.id) row.append(topic(threadId));
    if (text) {
      const prefix = kind === "channel" ? t("Current description · ", "当前说明 · ") : "";
      if (text.length <= 500) row.append(el("p", "", prefix + text));
      else {
        const detail = el("details");
        detail.append(el("summary", "", prefix + text.slice(0, 170) + "… " + t("Full text", "查看全文")));
        detail.ontoggle = () => {
          if (detail.open && detail.childElementCount === 1) detail.append(el("p", "", text));
        };
        row.append(detail);
      }
    }
    if (post?.notifiedPaths?.length && !notice)
      row.append(el("small", "", t("Named · ", "点名 · ") + post.notifiedPaths.join(", ")));
    return row;
  }

  function rebuild() {
    events = [];
    unmatched = 0;
    posts = new Map(data.posts.map(post => [post.id, post]));
    for (const channel of data.channels) {
      if (Number.isFinite(channel.createdAt)) events.push({kind: "channel", at: channel.createdAt,
        actor: channel.author, nodeId: channel.nodeId, channel: channel.name, text: channel.description});
    }
    for (const post of data.posts) events.push({kind: post.threadId === post.id ? "post" : "reply",
      actor: post.author, nodeId: post.nodeId, at: post.createdAt, post, threadId: post.threadId,
      channel: post.channel, text: post.text});
    for (const [nodeId, node] of data.nodes) {
      const result = data.activity.get(nodeId);
      if (!result || result.unavailable) continue;
      const actor = node.titleForBoard;
      // A change belongs to the caller's history, even when it targets another agent.
      for (const change of result.changes) {
        const target = change.target !== node.path ? change.target : null;
        events.push({kind: change.enabled ? "subscribe" : "unsubscribe", at: change.at,
          actor, nodeId, target, targetId: data.nodeAt(target, change.at)?.id,
          channel: change.channel, threadId: change.threadId});
      }
      for (const request of result.unconfirmed || []) {
        const operation = request.subscribe && request.unsubscribe ? t("Subscribe / unsubscribe", "订阅和取消订阅")
          : request.subscribe ? labels.subscribe : labels.unsubscribe;
        events.push({kind: "unconfirmed", at: request.at, actor, nodeId,
          text: t(operation + " appeared in the tool input. No matching confirmation was recorded.",
            "工具输入中包含「" + operation + "」，未找到对应的确认结果。此处显示请求时间。")});
      }
      for (const item of result.items) {
        const post = posts.get(item.id);
        if (!post || post.threadId !== item.threadId) {
          unmatched++;
          continue;
        }
        if (post.nodeId === nodeId) continue;
        events.push({kind: "notice", at: item.receivedAt, actor, nodeId, post, threadId: post.threadId,
          channel: post.channel, text: post.text, notice: data.notifyKind(post, node)});
      }
    }
    events.sort((a, b) => a.at - b.at);
    showCurrent();
    filter();
    progress();
  }

  function filter() {
    const query = search.value.trim().toLowerCase();
    const rows = events.filter(event => {
      if (agent.value && agent.value !== event.nodeId && agent.value !== event.targetId) return false;
      if (kind.value === "mention" ? event.notice !== "named" : kind.value && event.kind !== kind.value) return false;
      return !query || [event.actor, event.nodeId, event.target, event.targetId, "#" + event.channel,
        event.threadId, event.post?.id, event.post?.author, event.text, posts.get(event.threadId)?.text,
        event.post?.notifiedPaths?.join(" ")].some(value => value?.toLowerCase().includes(query));
    });
    summary.textContent = t(rows.length + " events", rows.length + " 条记录");
    order.textContent = newest ? t("Newest first ↓", "最新在前 ↓") : t("Oldest first ↑", "最早在前 ↑");
    showEvents(newest ? rows.reverse() : rows);
    if (!rows.length) {
      const empty = el("p", "", t("No matching events in loaded records.", "已加载的记录中暂无匹配事件。"));
      empty.className = "empty";
      list.append(empty);
    }
  }

  function missing(id) {
    const result = data.activity.get(id);
    return !result || result.unavailable;
  }

  function progress() {
    const total = data.nodes.size;
    let loaded = 0, partial = 0;
    for (const id of data.nodes.keys()) {
      if (missing(id)) continue;
      loaded++;
      if (data.activity.get(id).partial) partial++;
      failed.delete(id);
    }
    const notes = [t(`Subscription actions and notices · ${loaded}/${total} agents`,
      `订阅操作与通知 · 已读取 ${loaded}/${total} 个节点`)];
    if (run) notes.push(t("Loading…", "正在读取…"));
    if (agent.value && !run && missing(agent.value)) notes.push(t("Selected agent not loaded", "所选节点未读取"));
    if (agent.value && loaded < total) notes.push(t("Other agents may have acted on its behalf", "其他节点可能有代操作"));
    if (data.state !== "ok") notes.push(t("Board data incomplete", "Board 数据不完整"));
    if (partial) notes.push(t(`${partial} partial histories`, `${partial} 个节点的记录不完整`));
    if (failed.size) notes.push(t(`${failed.size} unavailable`, `${failed.size} 个节点不可用`));
    if (unmatched) notes.push(t(`${unmatched} notices without a matching message`, `${unmatched} 条通知未匹配到消息`));
    if (error) notes.push(error);
    status.textContent = notes.join(" · ");
    one.hidden = !!run || !agent.value || !missing(agent.value);
    one.textContent = failed.has(agent.value) ? t("Retry selected", "重试所选节点") : t("Load selected", "读取所选节点");
    all.hidden = !!run || loaded === total;
    all.textContent = failed.size || error ? t("Retry all missing agents", "重试全部未读节点") : t("Load all records", "读取全部记录");
    cancel.hidden = !run;
  }

  async function read(ids) {
    const request = run = {};
    error = "";
    progress();
    try {
      for (let start = 0; start < ids.length; start += 16) {
        const batch = ids.slice(start, start + 16);
        const results = await loadActivity(batch);
        if (request !== run) return;
        for (const result of results) {
          if (result.unavailable) failed.add(result.agentId);
          else data.activity.set(result.agentId, result);
        }
        progress();
      }
    } catch (err) {
      if (request !== run) return;
      error = err.message;
    }
    run = null;
    rebuild();
  }

  function stop() {
    // The current request may still finish in the shared cache. Never start another batch.
    if (!run) return;
    run = null;
    rebuild();
  }

  function render(snapshot) {
    stop();
    if (snapshot.rootId !== data?.rootId) {
      search.value = kind.value = agent.value = "";
      current.open = false;
    }
    data = snapshot;
    failed.clear();
    error = "";
    if (!container.hidden) prepare(agent.value);
  }

  function prepare(selected) {
    agent.replaceChildren(new Option(t("All agents", "全部节点"), ""));
    for (const node of data.nodes.values()) {
      const name = data.authors.get(node.path) === null ? node.titleForBoard + " · " + node.id.slice(-8) : node.titleForBoard;
      const option = new Option(name, node.id, false, node.id === selected);
      option.title = node.id;
      agent.add(option);
    }
    rebuild();
  }

  function open(id) {
    stop();
    search.value = kind.value = "";
    current.open = false;
    prepare(id);
    if (id && missing(id)) read([id]);
  }

  all.onclick = () => read([...data.nodes.keys()].filter(missing));
  one.onclick = () => read([agent.value]);
  cancel.onclick = stop;
  agent.onchange = () => {
    showCurrent();
    filter();
    progress();
  };
  kind.onchange = search.oninput = filter;
  order.onclick = () => {
    newest = !newest;
    filter();
  };
  return { render, open, stop };
}
