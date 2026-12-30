function createTimeline(container, t, locate, loadActivity, help, openMessage, channelMembers) {
  function el(tag, id = "", text = "") {
    const item = document.createElement(tag);
    if (id) item.id = id;
    item.textContent = text;
    return item;
  }
  const entries = help.timeline;
  const tools = el("div", "timeline-tools");
  const channel = el("select", "timeline-channel");
  channel.setAttribute("aria-label", t("Channel", "频道"));
  const agent = el("select", "timeline-agent");
  agent.setAttribute("aria-label", t("Agent", "节点"));
  const kind = el("select", "timeline-kind");
  kind.setAttribute("aria-label", t("Event type", "事件类型"));
  kind.add(new Option(entries.all.label, ""));
  const historyKinds = ["subscribe", "unsubscribe", "notice", "mention", "read", "unconfirmed"];
  for (const key of ["channel", "post", "reply", ...historyKinds])
    kind.add(new Option(entries[key].label, key));
  const search = el("input", "timeline-search");
  search.type = "search";
  search.maxLength = 256;
  search.placeholder = t("Message, channel, path or ID", "消息、频道、路径或 ID");
  search.setAttribute("aria-label", search.placeholder);
  tools.append(channel, agent, kind, search);

  const actions = el("div", "timeline-actions");
  const status = el("span", "timeline-status");
  status.setAttribute("role", "status");
  const locateAgent = el("button", "timeline-locate", t("Locate in tree", "树中定位"));
  locateAgent.onclick = () => locate(agent.value);
  const one = el("button", "load-agent", t("Load selected", "读取所选节点"));
  const all = el("button", "load-timeline");
  const cancel = el("button", "stop-timeline", t("Stop", "停止读取"));
  actions.append(status, locateAgent, one, all, cancel);
  const feed = el("div", "timeline-feed");
  const members = el("div", "timeline-members");
  const current = el("details", "timeline-current");
  const legend = el("summary");
  current.append(legend, el("p", "", t(
    "Only the agent filter applies here. Subscriptions may be automatic. The snapshot has no dates for these states.",
    "这里只按节点筛选，不受频道、事件类型和搜索影响。当前订阅包含自动订阅，快照没有记录这些状态的生效时间。")));
  const states = el("div", "timeline-states");
  const bar = el("div", "timeline-bar");
  const summary = el("span", "timeline-summary");
  const order = el("button", "timeline-order");
  const list = el("div", "timeline-list");
  const empty = el("p");
  empty.className = "empty";
  bar.append(el("h2", "", t("Activity timeline", "事件时间线")), summary, order);
  feed.append(members, actions, current, bar, list);
  const eventKey = () => kind.value || "all";
  const hint = help.hints("timeline", entries, eventKey, [[channel, "channels"], [agent, "agent"], [kind, eventKey]]);
  container.append(tools, hint.box, feed);

  let data, run, error, events, posts, historyCount, returnTo;
  let newest = true, unmatched, unmatchedReads;
  const failed = new Set();
  const locale = t("en", "zh-CN");
  const date = new Intl.DateTimeFormat(locale, {dateStyle: "short"});
  const clock = new Intl.DateTimeFormat(locale, {timeStyle: "medium", hourCycle: "h23"});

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
      container.scrollTop = feed.scrollTop = 0;
    }
    prev.onclick = () => display(select.selectedIndex - 1);
    next.onclick = () => display(select.selectedIndex + 1);
    select.onchange = () => display(select.selectedIndex);
    return (items, preserve) => {
      rows = items;
      const count = Math.ceil(items.length / 25);
      const page = preserve ? Math.max(0, Math.min(select.selectedIndex, count - 1)) : 0;
      controls.hidden = count < 2;
      if (count !== select.length) select.replaceChildren(...Array.from({length: count},
        (_, i) => new Option((i + 1) + " / " + count, i)));
      display(page);
    };
  }
  const showEvents = pages(bar, list, "timeline-page", eventRow);
  const showStates = pages(current, states, "timeline-state-page", stateRow);
  current.append(states);

  function person(nodeId, path) {
    if (!nodeId) return el("span", "", path || t("Unknown agent", "节点未知"));
    const button = el("button", "", data.nodes.get(nodeId).titleForBoard);
    button.className = "timeline-locate";
    button.classList.toggle("selected", agent.value === nodeId);
    button.title = t("Locate in agent tree", "在派发树中定位") + " · " + nodeId;
    button.onclick = () => locate(nodeId);
    return button;
  }

  function topic(id, includeAuthor = false) {
    const head = posts.get(id);
    const title = head?.text.replace(/\s+/g, " ").trim();
    const line = el("small", "", t("Original post · ", "主帖 · "));
    if (includeAuthor && head) line.append(person(head.nodeId, head.author), " · ");
    line.append(title ? title.slice(0, 90) + (title.length > 90 ? "…" : "") : id);
    line.title = id;
    return line;
  }

  function scope(channel, threadId) {
    if (!threadId) return t("new posts in #" + channel, "#" + channel + " 的新主帖");
    const name = channel || posts.get(threadId)?.channel;
    return t("replies to this post" + (name ? " in #" + name : ""),
      (name ? "#" + name + " 中" : "") + "这条主帖的回复");
  }

  function stateRow({node, following, channel, threadId}) {
    const row = el("div");
    row.append(person(node.id, node.titleForBoard),
      following ? t(" follows ", " 已订阅 ") : t(" opted out of ", " 已退订 "),
      scope(channel, threadId));
    if (threadId) row.append(topic(threadId, true));
    return row;
  }

  function showCurrent(preserve = false) {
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
      `当前状态 · 订阅 ${subs} 项 · 已退订 ${outs} 项（无时间记录）`);
    showStates(rows, preserve);
    if (!data.subscriptions || !data.optOuts) states.prepend(el("p", "",
      t("A dash means the current state is unavailable.", "破折号表示相应的当前状态不可用。")));
  }

  function describe(event) {
    const {kind, nodeId, actor, targetId, target, channel, post, threadId} = event;
    const action = el("span");
    action.className = "timeline-action";
    action.append(person(nodeId, actor));
    const verb = (en, zh) => el("strong", "", t(en, zh));
    const self = nodeId && nodeId === targetId;
    const reply = threadId !== post?.id;
    if (kind === "subscribe" || kind === "unsubscribe") {
      const on = kind === "subscribe";
      if (target) {
        action.append(verb(on ? " subscribed " : " unsubscribed ", " 替 "), person(targetId, target),
          verb(on ? " to " : " from ", on ? " 订阅了 " : " 退订了 "));
      } else action.append(on ? verb(" subscribed to ", " 订阅了 ") : verb(" unsubscribed from ", " 退订了 "));
      action.append(scope(channel, threadId));
      return action;
    }
    if (kind === "notice") {
      action.append(verb(" notified ", " 的通知已送达 "), person(targetId, target));
    } else if (kind === "read") {
      action.append(verb(" retrieved ", " 通过工具取回了 "));
      if (self) action.append(reply ? t("its own reply", "自己的回复") : t("its own post", "自己的主帖"));
      else action.append(t(reply ? "a reply by " : "a post by ", ""), person(targetId, target),
        t("", reply ? " 的回复" : " 的主帖"));
    } else if (kind === "reply") {
      if (self) action.append(verb(" replied to its own post", " 回复了自己的主帖"));
      else action.append(verb(" replied to a post by ", " 回复了 "), person(targetId, target), t("", " 的主帖"));
    } else if (kind === "post") action.append(verb(" started a discussion", " 发布了主帖"));
    else if (kind === "channel") {
      action.append(verb(" created ", " 创建了频道 "), "#" + channel);
      return action;
    } else action.append(el("strong", "", " · " + entries.unconfirmed.label));
    if (channel) action.append(" · #" + channel);
    return action;
  }

  function eventRow(event) {
    const {kind, at, post, notice, read, threadId, text} = event;
    const row = el("article");
    row.dataset.kind = kind;
    const time = el("time", "", clock.format(at));
    time.append(el("span", "", date.format(at)));
    time.dateTime = time.title = new Date(at).toISOString();
    const body = el("div");
    const meta = el("div");
    meta.className = "timeline-meta";
    meta.append(describe(event));
    if (notice) {
      row.dataset.mentioned = String(notice === "named");
      meta.append(el("span", "", help.board[notice].label));
    }
    if (read) {
      row.dataset.partial = String(read.partial);
      const tool = read.source === "thread" ? "read_thread" : "read_post";
      meta.append(el("span", "", tool + " · " + (read.partial ? t("Preview or excerpt", "预览或片段") : t("Full text", "全文"))));
    }
    if (post?.silent) meta.append(t("Silent", "静默追加"));
    row.append(time, body);
    body.append(meta);
    if (threadId && threadId !== post?.id) body.append(topic(threadId, !post));
    if (text) {
      const prefix = kind === "channel" ? t("Current description · ", "当前说明 · ")
        : notice || read?.partial ? t("Board message · ", "Board 原文 · ") : "";
      if (text.length <= 500) body.append(el("p", "", prefix + text));
      else {
        const detail = el("details");
        detail.append(el("summary", "", prefix + text.slice(0, 170) + "… " + t("Full text", "查看全文")));
        detail.ontoggle = () => {
          if (detail.open && detail.childElementCount === 1) detail.append(el("p", "", text));
        };
        body.append(detail);
      }
    }
    if (post?.notifiedPaths?.length && !notice && !read)
      body.append(el("small", "", t("Named in request · ", "请求点名通知 · ") + post.notifiedPaths.join(", ")));
    if (post) {
      const proof = notice ? event.targetId : read ? event.nodeId : null;
      const button = el("button");
      button.className = "timeline-message";
      button.dataset.id = post.id;
      if (proof) button.dataset.agent = proof;
      button.title = t("Show message details on Board", "在 Board 查看消息去向");
      button.setAttribute("aria-label", [button.title, date.format(at), clock.format(at), meta.textContent].join(" · "));
      // Match the exact delivery or retrieval even if more history arrived while Board was visible.
      const record = read || event.delivery || post;
      if (returnTo?.record === record) returnTo.button = button;
      button.onclick = () => {
        returnTo = {record, button};
        openMessage(post.id, proof);
      };
      row.append(button);
      // Keep tree links, full-text disclosures and text selection independent of the row action.
      row.onclick = e => {
        if (!e.target.closest("button, details") && window.getSelection().isCollapsed) button.click();
      };
    }
    return row;
  }

  function rebuild(preserve = false) {
    const scroll = preserve ? feed.scrollTop : 0;
    const compactScroll = preserve ? container.scrollTop : 0;
    historyCount = data.activity.size;
    events = [];
    unmatched = unmatchedReads = 0;
    posts = new Map(data.posts.map(post => [post.id, post]));
    for (const channel of data.channels) {
      if (Number.isFinite(channel.createdAt)) events.push({kind: "channel", at: channel.createdAt,
        actor: channel.author, nodeId: channel.nodeId, channel: channel.name, text: channel.description});
    }
    for (const post of data.posts) {
      const reply = post.threadId !== post.id;
      const head = reply ? posts.get(post.threadId) : null;
      events.push({kind: reply ? "reply" : "post", actor: post.author, nodeId: post.nodeId,
        target: head?.author, targetId: head?.nodeId, at: post.createdAt, post, threadId: post.threadId,
        channel: post.channel, text: post.text});
    }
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
          : request.subscribe ? t("Subscribe", "订阅") : t("Unsubscribe", "取消订阅");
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
        events.push({kind: "notice", at: item.receivedAt, actor: post.author, nodeId: post.nodeId,
          target: actor, targetId: nodeId, post, threadId: post.threadId, channel: post.channel,
          text: post.text, delivery: item, notice: data.notifyKind(post, node)});
      }
      // A tool may return the same post more than once. Keep each documented result.
      for (const read of result.reads || []) {
        const post = posts.get(read.id);
        if (!post || post.threadId !== read.threadId || !Number.isFinite(read.at)) {
          unmatchedReads++;
          continue;
        }
        events.push({kind: "read", at: read.at, actor, nodeId, target: post.author, targetId: post.nodeId,
          read, post, threadId: post.threadId, channel: post.channel, text: post.text});
      }
    }
    events.sort((a, b) => a.at - b.at);
    showCurrent(preserve);
    filter(preserve);
    progress();
    feed.scrollTop = scroll;
    container.scrollTop = compactScroll;
  }

  function totals(rows) {
    const count = t(rows.length + (rows.length === 1 ? " event" : " events"), rows.length + " 条记录");
    if (!agent.value || !kind.value || !rows.length) return count;
    let own = 0;
    for (const event of rows) if (event.nodeId === agent.value) own++;
    const other = rows.length - own;
    switch (kind.value) {
      case "notice":
      case "mention":
        return count + t(` · ${own} sent · ${other} received`, ` · 发出 ${own} · 收到 ${other}`);
      case "read":
        return count + t(` · ${own} retrieved · ${other} by others`, ` · 主动取回 ${own} · 被取回 ${other}`);
      case "reply":
        return count + t(` · ${own} written · ${other} by others`, ` · 自己回复 ${own} · 他人回复 ${other}`);
      case "subscribe":
      case "unsubscribe":
        return count + t(` · ${own} initiated · ${other} by others`, ` · 自己操作 ${own} · 他人代办 ${other}`);
      default: return count;
    }
  }

  function emptyState() {
    if (!empty.isConnected) return;
    const history = historyKinds.includes(kind.value);
    if (history && run) {
      summary.textContent = t("Loading history…", "正在读取历史…");
      empty.textContent = t("Results will appear when loading finishes.", "读取结束后将显示结果。");
    } else if (history && !data.activity.size) {
      summary.textContent = t("History not loaded", "尚未读取历史");
      empty.textContent = t("Load records above, or choose an agent and load its history.",
        "点击上方按钮读取全部记录，也可以先选择一个节点，再读取它的历史。");
    } else empty.textContent = t("No matching events in loaded records.", "已加载的记录中暂无匹配事件。");
  }

  function filter(preserve = false) {
    hint.update();
    const query = search.value.trim().toLowerCase();
    const room = channel.value, selected = agent.value, type = kind.value;
    const rows = events.filter(event => {
      if (room && room !== event.channel) return false;
      if (selected && selected !== event.nodeId && selected !== event.targetId) return false;
      if (type === "mention" ? event.notice !== "named" : type && event.kind !== type) return false;
      if (!query) return true;
      const head = posts.get(event.threadId);
      const named = event.kind === "post" || event.kind === "reply" ? event.post.notifiedPaths : null;
      return [event.actor, event.nodeId, event.target, event.targetId, event.channel && "#" + event.channel,
        event.threadId, event.post?.id, event.text, head?.text, event.post ? null : head?.author, named?.join(" ")]
        .some(value => value?.toLowerCase().includes(query));
    });
    summary.textContent = totals(rows);
    order.textContent = newest ? t("Newest first ↓", "最新在前 ↓") : t("Oldest first ↑", "最早在前 ↑");
    order.hidden = rows.length < 2;
    showEvents(newest ? rows.reverse() : rows, preserve);
    if (!rows.length) {
      list.append(empty);
      emptyState();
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
    const notes = [t(`Subscription changes, deliveries and retrievals · ${loaded}/${total} agents loaded`,
      `订阅变更、通知送达与工具读取 · 已加载 ${loaded}/${total} 个节点`)];
    if (run) notes.push(t("Loading…", "正在读取…"));
    if (agent.value && !run && missing(agent.value)) notes.push(t("Selected agent not loaded", "所选节点未读取"));
    if (agent.value && total - loaded > Number(missing(agent.value)))
      notes.push(t("Other histories may show who received or retrieved its posts or acted on its behalf",
        "其他节点的历史可补充谁收到了它的通知、取回了它的消息或替它操作"));
    if (data.state !== "ok") notes.push(t("Board data incomplete", "Board 数据不完整"));
    if (partial) notes.push(t(`${partial} partial histories`, `${partial} 个节点的记录不完整`));
    if (failed.size) notes.push(t(`${failed.size} unavailable`, `${failed.size} 个节点不可用`));
    if (unmatched) notes.push(t(`${unmatched} notices without a matching message`, `${unmatched} 条通知未匹配到消息`));
    if (unmatchedReads) notes.push(t(`${unmatchedReads} unmatched retrievals`, `${unmatchedReads} 次工具读取未匹配到消息`));
    if (error) notes.push(error);
    status.textContent = notes.join(" · ");
    locateAgent.hidden = !agent.value;
    one.hidden = !!run || !agent.value || !missing(agent.value);
    one.textContent = failed.has(agent.value) ? t("Retry selected", "重试所选节点") : t("Load selected", "读取所选节点");
    all.hidden = !!run || loaded === total;
    all.textContent = failed.size || error ? t("Retry missing histories", "重试未加载的节点") : t("Load all records", "读取全部记录");
    cancel.hidden = !run;
    emptyState();
  }

  async function read(ids) {
    const request = run = { activity: data.activity };
    error = "";
    progress();
    try {
      for (let start = 0; start < ids.length; start += 16) {
        const batch = ids.slice(start, start + 16);
        const results = await loadActivity(batch);
        if (request !== run) {
          // A stopped batch may have filled this snapshot's cache after Stop refreshed the list.
          if (!run && request.activity === data.activity && !container.hidden) resume();
          return;
        }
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
    rebuild(true);
  }

  function render(snapshot) {
    stop();
    if (snapshot.rootId !== data?.rootId) {
      search.value = kind.value = channel.value = agent.value = "";
      current.open = false;
    }
    data = snapshot;
    events = posts = returnTo = null;
    failed.clear();
    error = "";
    if (!container.hidden) prepare(agent.value);
  }

  function prepare(selected) {
    const previous = channel.value;
    channel.replaceChildren(new Option(t("All channels", "全部频道") + " (" + data.channels.length + ")", ""));
    for (const {name, description} of data.channels) {
      const option = new Option("#" + name, name, false, name === previous);
      option.title = description || name;
      channel.add(option);
    }
    channel.disabled = !data.channels.length;
    showMembers();
    agent.replaceChildren(new Option(t("All agents", "全部节点"), ""));
    for (const node of data.nodes.values()) {
      const option = new Option(node.titleForBoard, node.id, false, node.id === selected);
      option.title = node.id;
      agent.add(option);
    }
    rebuild();
  }

  function showMembers() {
    members.replaceChildren();
    if (channel.value) members.append(channelMembers(channel.value));
  }

  function open(id) {
    stop();
    returnTo = null;
    search.value = kind.value = channel.value = "";
    current.open = false;
    prepare(id);
    if (id && missing(id)) read([id]);
  }

  // The cache only grows within a snapshot. Keep the original rows and position on a round trip.
  function resume() {
    if (!events) prepare(agent.value);
    else if (!run && historyCount !== data.activity.size) rebuild(true);
    returnTo?.button.focus({preventScroll: true});
    returnTo = null;
  }

  all.onclick = () => read([...data.nodes.keys()].filter(missing));
  one.onclick = () => read([agent.value]);
  cancel.onclick = stop;
  agent.onchange = () => {
    showCurrent();
    filter();
    progress();
  };
  channel.onchange = () => {
    showMembers();
    filter();
  };
  kind.onchange = search.oninput = () => filter();
  order.onclick = () => {
    newest = !newest;
    filter();
  };
  return { render, open, resume, stop };
}
