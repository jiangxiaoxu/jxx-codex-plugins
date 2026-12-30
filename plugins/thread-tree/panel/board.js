// Keep paths copyable and let the browser wrap at component boundaries first.
function boardPath(text) {
  const path = document.createDocumentFragment();
  for (const part of text.split(/(?<=[/_])/)) {
    if (path.firstChild) path.append(document.createElement("wbr"));
    path.append(part);
  }
  return path;
}

function createBoard(container, t, locate, loadActivity, help, openTimeline) {
  function element(tag, className, text = "") {
    const node = document.createElement(tag);
    node.className = className;
    node.textContent = text;
    return node;
  }

  function select(id, label) {
    const control = element("select", "");
    if (id) control.id = id;
    control.setAttribute("aria-label", label);
    return control;
  }

  const info = help.board;
  const tools = element("div", "board-tools");
  const channel = select("channel-filter", t("Channel", "频道"));
  const search = element("input", "");
  search.id = "board-search";
  search.type = "search";
  search.maxLength = 256;
  const people = element("div", "channel-action");
  const filters = element("div", "agent-filters");
  const name = element("strong", "board-agent");
  const mode = select("board-mode", t("Agent filter", "按 Agent 与消息的关系筛选"));
  for (const key of ["related", "posts", "mentioned", "inbox", "read", "subscriptions"])
    mode.add(new Option(info[key].label, key));
  const target = select("subscription-target", t("Subscription target", "订阅目标"));
  const kind = select("notice-kind", t("Notification source", "通知来源"));
  const kinds = {
    "": t("All notifications", "全部通知"), subscription: info.subscription.label,
    named: info.named.label, unknown: info.unknown.label,
  };
  for (const [key, label] of Object.entries(kinds)) kind.add(new Option(label, key));
  const jump = element("button", "", t("Locate in tree", "树中定位"));
  jump.id = "locate-agent";
  jump.prepend(icon("focus"));
  const clear = element("button", "");
  clear.id = "clear-author";
  clear.title = t("Clear agent filter", "取消节点筛选");
  clear.setAttribute("aria-label", clear.title);
  clear.append(icon("close"));
  filters.append(name, mode, target, kind, jump, clear);
  tools.append(channel, search, people, filters);

  const bar = element("div", "board-summary");
  const summary = element("span", "");
  summary.setAttribute("role", "status");
  const work = element("div", "board-work");
  const feed = element("div", "board-feed");
  work.append(feed);
  const targetKey = () => !target.value ? "targets" : target.value === "targets" ? "subscriptions"
    : target.value.startsWith("c:") ? "channel" : "thread";
  const noticeKey = () => kind.value || "inbox";
  const currentKey = () => {
    if (!agent) return search.value.trim() ? "matches" : "all";
    if (mode.value === "subscriptions") return targetKey();
    return mode.value === "inbox" ? noticeKey() : mode.value;
  };
  const hint = help.hints("board", info, currentKey, [
    [mode, () => mode.value], [clear, "clear"], [channel, "all"], [search, "matches"],
    [target, targetKey], [kind, noticeKey],
  ]);
  container.append(tools, hint.box, bar, work);

  const date = new Intl.DateTimeFormat(t("en", "zh-CN"), { dateStyle: "short", timeStyle: "medium", hour12: false });
  const shortDate = new Intl.DateTimeFormat(t("en", "zh-CN"), {
    month: "numeric", day: "numeric", hour: "2-digit", minute: "2-digit", hour12: false,
  });
  function timestamp(ms) {
    return Number.isFinite(ms) && Number.isFinite(new Date(ms).getTime()) ? date.format(ms) : "—";
  }

  function excerpt(post) {
    // Board has no separate title. Use the first line or sentence as a short label.
    const text = post.text.slice(0, 250).trim().split(/[\r\n。！？]|[.!?](?=\s|$)/, 1)[0].trim();
    if (!text) return post.id;
    const chars = Array.from(text);
    return chars.length > 48 ? chars.slice(0, 48).join("") + "…" : text;
  }

  const states = {
    missing: t("No local board database found.", "未找到本地 Board 数据库。"),
    unavailable: t("Could not read the board. Refresh to try again.", "无法读取 Board，请刷新重试。"),
    partial: t("Some board data could not be read.", "部分 Board 数据无法读取。"),
    tooLarge: t("The board exceeded the snapshot size limit.", "Board 数据超出快照大小限制。"),
  };
  const pageSize = 20;
  const messages = new Map(), members = new Map();
  const expanded = new Map(), replyPages = new Map();
  const loading = new Set(), errors = new Map();
  let snapshot, agent, topics, subscriptions, history;
  let page = 0, panel, detail;
  const relations = createMessageDetails(t, element, timestamp, openAgent, openTimeline, () => closeDetails(true));

  function render(data) {
    const same = data.rootId === snapshot?.rootId;
    const previous = same ? channel.value : "";
    if (!same) search.value = kind.value = "";
    agent = same && agent ? data.nodes.get(agent.id) : null;
    loading.clear();
    errors.clear();
    snapshot = data;
    channel.replaceChildren(new Option(t("All channels", "全部频道") + " (" + data.channels.length + ")", ""));
    for (const { name, description } of data.channels) {
      const option = new Option("#" + name, name, false, name === previous);
      option.title = description || name;
      channel.append(option);
    }
    channel.disabled = !data.channels.length;

    // The storage layer returns messages in chronological order, including ties.
    const byId = new Map();
    messages.clear();
    for (const post of data.posts) {
      messages.set(post.id, post);
      if (post.id === post.threadId) byId.set(post.id, { post, replies: [] });
    }
    data.posts.forEach((post, index) => {
      const topic = byId.get(post.threadId);
      if (!topic) return;
      if (post.id !== post.threadId) topic.replies.push(post);
      topic.last = index;
    });
    topics = Array.from(byId.values()).sort((a, b) => b.last - a.last);

    // Count only visible nodes. A path can belong to more than one agent.
    members.clear();
    function collect(key, node) {
      if (!members.has(key)) members.set(key, new Set());
      members.get(key).add(node);
    }
    for (const [id, item] of data.subscriptions || []) {
      const node = data.nodes.get(id);
      if (!node) continue;
      for (const room of item.channels) collect("c:" + room, node);
      for (const thread of item.threads) collect("t:" + thread, node);
    }
    if (agent && mode.value === "subscriptions") targets(target.value);
    show({ preserve: same });
  }

  function targets(selected = "targets") {
    const sub = snapshot.subscriptions?.get(agent.id);
    const rooms = new Set(snapshot.channels.map(item => item.name));
    subscriptions = [];
    for (const room of sub?.channels || []) {
      subscriptions.push({ key: "c:" + room, room, label: "#" + room, missing: !rooms.has(room) });
    }
    for (const id of sub?.threads || []) {
      const post = messages.get(id);
      const missing = post?.threadId !== id;
      subscriptions.push({ key: "t:" + id, room: missing ? null : post.channel, missing,
        label: missing ? id : excerpt(post), post: missing ? null : post });
    }
    const options = document.createDocumentFragment();
    options.append(new Option(t("Current list", "订阅列表") + " (" + subscriptions.length + ")", "targets"),
      new Option(info.targets.label, ""));
    for (const { key, room, post, label, missing } of subscriptions) {
      const scope = missing ? t("Unavailable", "不可用") : !post ? info.channel.label
        : info.thread.label + " · #" + room + " · " + post.author;
      options.append(new Option(scope + " · " + label, key));
    }
    target.replaceChildren(options);
    target.value = selected;
    if (target.selectedIndex < 0) target.selectedIndex = 0;
  }

  function openAgent(id, next = "related") {
    agent = snapshot.nodes.get(id);
    if (!agent) return;
    channel.value = search.value = kind.value = "";
    mode.value = next;
    applyMode();
    mode.focus({ preventScroll: true });
  }

  function applyMode() {
    if (mode.value === "subscriptions") targets();
    if ((mode.value === "inbox" || mode.value === "read") && !snapshot.activity.has(agent.id)) {
      requestHistory();
    } else show();
  }

  async function requestHistory() {
    const current = snapshot, id = agent.id;
    if (loading.has(id)) return show();
    errors.delete(id);
    loading.add(id);
    show();
    try {
      const [record] = await loadActivity([id]);
      if (record.unavailable) throw new Error(t("No readable history for this agent.", "无法读取该节点的记录。"));
    } catch (error) {
      if (current === snapshot) errors.set(id, error.message);
    } finally {
      if (current === snapshot) {
        loading.delete(id);
        resume(agent?.id === id && usesHistory());
      }
    }
  }

  function usesHistory() {
    return agent && ["related", "inbox", "read"].includes(mode.value);
  }

  function readHistory() {
    const record = snapshot.activity.get(agent.id);
    const notices = new Map(), reads = new Map();
    if (!record || record.unavailable) {
      if (loading.has(agent.id)) note(t("Loading this agent’s history…", "正在读取该节点的历史记录…"));
      else {
        const error = errors.get(agent.id);
        const text = error || t("Delivery and retrieval history not loaded.", "尚未读取送达和取回记录。");
        const retry = element("button", "", error ? t("Retry", "重试") : t("Load agent history", "读取该节点历史"));
        retry.id = "retry-inbox";
        retry.onclick = requestHistory;
        note(text).append(retry);
      }
      return { notices, reads };
    }
    let skipped = 0;
    for (const item of record.items) {
      const post = messages.get(item.id);
      if (!post || post.threadId !== item.threadId) { skipped++; continue; }
      if (post.nodeId === agent.id) continue;
      notices.set(post.id, { kind: snapshot.notifyKind(post, agent), at: item.receivedAt });
    }
    for (const item of record.reads || []) {
      if (messages.get(item.id)?.threadId !== item.threadId || !Number.isFinite(item.at)) { skipped++; continue; }
      // Each message appears once. The timeline lists every retrieval.
      const latest = reads.get(item.id);
      if (!latest || latest.at <= item.at) reads.set(item.id, item);
    }
    if (record.partial || skipped)
      note(t("Some history or Board messages could not be matched.", "部分历史记录或 Board 消息无法核对。"));
    return { record, notices, reads };
  }

  function mentioned(post) {
    return agent.path && post.notifiedPaths?.includes(agent.path)
      && snapshot.nodeAt(agent.path, post.createdAt)?.id === agent.id;
  }

  function subscribed(key) {
    return (!target.value || target.value === key) && members.get(key)?.has(agent);
  }

  function include(post) {
    if (!agent) return true;
    switch (mode.value) {
      case "posts": return post.nodeId === agent.id;
      case "mentioned": return mentioned(post);
      case "inbox": return history.notices.has(post.id) && (!kind.value || history.notices.get(post.id).kind === kind.value);
      case "read": return history.reads.has(post.id);
      case "subscriptions": return subscribed(post.id === post.threadId ? "c:" + post.channel : "t:" + post.threadId);
      case "related": return post.nodeId === agent.id || mentioned(post) || history.notices.has(post.id) || history.reads.has(post.id);
    }
  }

  function note(text) {
    const row = element("div", "board-notice", text);
    feed.append(row);
    return row;
  }

  function agentLink(node, cls, open = openAgent) {
    const link = element("button", cls);
    link.append(boardPath(node.titleForBoard));
    link.dataset.agent = node.id;
    link.dataset.path = node.path || "";
    link.title = t("Related messages", "相关消息") + " · " + node.titleForBoard + "\n" + node.id;
    link.onclick = () => open(node.id);
    return link;
  }

  function closeMembers(restore = false) {
    if (!panel) return;
    const { button, list } = panel;
    panel = null;
    list.remove();
    button.setAttribute("aria-expanded", "false");
    if (restore) button.focus({ preventScroll: true });
  }

  function memberButton(key, title, place, timelineAgent) {
    const isRoom = key.startsWith("c:");
    const button = element("button", "members " + (isRoom ? "channel-members" : "discussion-members"),
      isRoom ? t("Channel subscribers", "频道订阅者") : t("Discussion subscribers", "讨论订阅者"));
    button.dataset.target = key;
    button.setAttribute("aria-expanded", "false");
    const nodes = members.get(key);
    button.prepend(icon("members"));
    button.append(element("strong", "", snapshot.subscriptions ? String(nodes?.size ?? 0) : "—"), icon("right"));
    function toggle() {
      const wasOpen = button.getAttribute("aria-expanded") === "true";
      if (timelineAgent) {
        if (wasOpen) {
          button.nextElementSibling.remove();
          button.setAttribute("aria-expanded", "false");
        }
      } else {
        closeDetails();
        closeMembers();
      }
      if (wasOpen) return;
      const list = element("div", "member-list");
      list.append(element("h3", "", isRoom ? t("Following new posts in #", "订阅新主帖 · #") + title
        : t("Following replies to ", "订阅讨论回复 · ") + title));
      if (nodes?.size) {
        const links = element("div", "member-links");
        for (const node of nodes) links.append(agentLink(node, "subscriber", timelineAgent));
        list.append(links);
      } else list.append(element("span", "", snapshot.subscriptions
        ? t("No subscribers in this tree.", "这棵树中暂无订阅者。")
        : t("Subscription data unavailable.", "暂无订阅数据。")));
      button.setAttribute("aria-expanded", "true");
      if (!timelineAgent) panel = { button, list };
      place(list);
    }
    button.onclick = toggle;
    return button;
  }

  function channelMembers(room, open) {
    const host = element("div", "channel-subscribers");
    const button = memberButton("c:" + room, room, list => host.append(list), open);
    host.append(button);
    host.onkeydown = e => {
      if (e.key === "Escape" && button.getAttribute("aria-expanded") === "true") {
        e.preventDefault();
        button.click();
        button.focus();
      }
    };
    return host;
  }

  function subscriptionRow(item) {
    const { key, room, label, missing, post } = item;
    const row = element("button", "subscription-link");
    row.dataset.target = key;
    const text = element("span", "");
    const description = missing ? t("Unavailable in this snapshot", "快照中不可用")
      : post ? t("Discussion · Replies in #", "讨论 · 关注回复 · #") + room + " · " + post.author
      : t("Channel · New posts", "频道 · 关注新主帖");
    text.append(element("strong", "", label), element("small", "", description));
    row.append(text, icon("right"));
    row.disabled = missing;
    if (!missing) row.onclick = () => {
      channel.value = room;
      search.value = "";
      agent = null;
      show({ jumpTo: post });
      const button = post ? feed.querySelector(".discussion[data-id=\"" + CSS.escape(post.id) + "\"] .discussion-members")
        : people.querySelector(".channel-members");
      button.click();
      button.focus({ preventScroll: true });
      button.scrollIntoView({ block: "nearest" });
    };
    return row;
  }

  function show({ preserve = false, jumpTo } = {}) {
    const top = preserve ? feed.scrollTop : 0;
    if (!preserve) {
      page = 0;
      expanded.clear();
      replyPages.clear();
    }
    closeMembers();
    closeDetails();
    feed.replaceChildren();
    bar.replaceChildren(summary);
    bar.hidden = !snapshot.channels.length;
    people.replaceChildren();
    if (channel.value) people.append(memberButton("c:" + channel.value, channel.value, list => {
      feed.prepend(list);
      feed.scrollTop = 0;
    }));
    filters.hidden = !agent;
    const following = agent && mode.value === "subscriptions";
    const listing = following && target.value === "targets";
    target.hidden = !following;
    kind.hidden = mode.value !== "inbox";
    if (agent) {
      name.replaceChildren(boardPath(agent.titleForBoard));
      name.title = agent.titleForBoard + "\n" + agent.id;
    }
    search.disabled = listing ? !subscriptions.length : !snapshot.posts.length;
    search.placeholder = listing ? t("Channel or discussion", "搜索频道或讨论") : t("Posts or authors", "搜索消息或作者");
    search.setAttribute("aria-label", search.placeholder);
    hint.update();

    const warning = states[snapshot.state];
    if (warning) note(warning);
    const channelInfo = snapshot.channels.find(item => item.name === channel.value);
    if (channelInfo?.description) feed.append(element("div", "board-description", channelInfo.description));
    history = usesHistory() ? readHistory() : null;
    if (history && !history.record && mode.value !== "related") { bar.hidden = true; return; }
    if (following && !subscriptions.length) {
      note(snapshot.subscriptions ? t("No current subscriptions.", "没有当前订阅。")
        : t("Subscription data unavailable.", "暂无订阅数据。"));
      bar.hidden = true;
      return;
    }

    const query = search.value.trim().toLowerCase();
    const contains = text => text?.toLowerCase().includes(query);
    if (listing) {
      const rows = subscriptions.filter(item => (!channel.value || channel.value === item.room)
        && (!query || contains(item.room) || contains(item.label) || contains(item.post?.text) || contains(item.post?.author)));
      summary.textContent = t("Current subscriptions", "当前订阅") + " · " + rows.length;
      bar.hidden = false;
      const list = element("div", "subscription-list");
      feed.append(list);
      paginate(bar, list, rows, subscriptionRow);
      if (!rows.length) note(t("No matching subscriptions.", "没有匹配的订阅。"));
      feed.scrollTop = top;
      return;
    }

    const filtering = !!(query || agent);
    const matches = post => include(post) && (!query || contains(post.text) || contains(post.author));
    const results = [];
    let count = 0;
    for (const { post, replies } of topics) {
      if (channel.value && channel.value !== post.channel) continue;
      const head = !!matches(post);
      const visible = filtering ? replies.filter(matches) : replies;
      const threadContext = following && !query && subscribed("t:" + post.id);
      if (!head && !visible.length && !threadContext) continue;
      count += Number(head) + visible.length;
      results.push({ post, head, replies: visible, total: replies.length });
    }
    const amounts = count + (filtering ? " matching" : "") + (count === 1 ? " message" : " messages");
    const discussions = results.length + (results.length === 1 ? " discussion" : " discussions");
    summary.textContent = t(amounts + " in " + discussions + " · Latest activity first",
      `${results.length} 个讨论中有 ${count} 条${filtering ? "匹配" : ""}消息 · 最近活动优先`);
    if (!results.length && (!warning || snapshot.channels.length)) {
      const empty = filtering ? t("No matching messages.", "没有匹配的消息。")
        : channel.value ? t("This channel has no messages.", "此频道暂无消息。")
        : t("No board messages in this thread.", "此线程暂无 Board 消息。");
      feed.append(element("p", "empty", empty));
    }
    if (jumpTo) {
      const index = results.findIndex(item => item.post.id === jumpTo.threadId);
      page = Math.floor(index / pageSize);
      expanded.set(jumpTo.threadId, true);
      if (jumpTo.id !== jumpTo.threadId) {
        const rows = results[index].replies;
        const fromEnd = rows.length - 1 - rows.indexOf(jumpTo);
        replyPages.set(jumpTo.threadId, Math.ceil(rows.length / pageSize) - 1 - Math.floor(fromEnd / pageSize));
      }
    }
    const list = element("div", "discussions");
    feed.append(list);
    paginate(bar, list, results, (item, index, rows) => {
      const first = index === 0;
      const room = item.post.channel;
      const section = discussion(item, filtering, first && !jumpTo);
      if (channel.value || (!first && room === rows[index - 1].post.channel)) return section;
      const heading = element("div", "board-channel");
      heading.append(element("strong", "", "#" + room), memberButton("c:" + room, room, list => heading.after(list)));
      const group = document.createDocumentFragment();
      group.append(heading, section);
      return group;
    });
    feed.scrollTop = top;
  }

  // Anchor reply pages at the newest message, keeping each page chronological.
  function paginate(host, list, items, build, threadId) {
    const pages = Math.max(1, Math.ceil(items.length / pageSize));
    const controls = element("div", "board-pages");
    const prev = element("button", "", "‹");
    const picker = select("", threadId ? t("Reply page", "回复页码") : t("Result page", "结果页码"));
    const next = element("button", "", "›");
    if (pages > 1) {
      prev.setAttribute("aria-label", t("Previous page", "上一页"));
      next.setAttribute("aria-label", t("Next page", "下一页"));
      for (let i = 0; i < pages; i++) picker.add(new Option(`${i + 1} / ${pages}`, String(i)));
      controls.append(prev, picker, next);
      host.append(controls);
    }
    function display(index) {
      if (detail && list.contains(detail.body)) closeDetails();
      if (!threadId) closeMembers();
      const start = threadId ? items.length - (pages - index) * pageSize : index * pageSize;
      list.replaceChildren(...items.slice(Math.max(0, start), start + pageSize).map(build));
      picker.selectedIndex = index;
      prev.disabled = index === 0;
      next.disabled = index === pages - 1;
      if (threadId) replyPages.set(threadId, index);
      else { page = index; feed.scrollTop = 0; }
    }
    prev.onclick = () => display(picker.selectedIndex - 1);
    next.onclick = () => display(picker.selectedIndex + 1);
    picker.onchange = () => display(picker.selectedIndex);
    display(Math.min(threadId ? replyPages.get(threadId) ?? pages - 1 : page, pages - 1));
  }

  function discussion({ post, head, replies, total }, filtering, first) {
    const article = element("article", "discussion");
    article.dataset.id = post.id;
    const header = element("div", "topic-heading");
    const title = excerpt(post);
    const toggle = element("button", "toggle-replies");
    const count = filtering ? Number(head) + replies.length : total;
    const label = filtering ? t(count === 1 ? "1 match" : count + " matches", count + " 条匹配")
      : t(count === 1 ? "1 reply" : count + " replies", count + " 条回复");
    toggle.append(icon("right"), element("span", "topic-title", title), element("span", "topic-count", label));
    toggle.title = title + " · " + post.id;
    header.append(toggle, memberButton("t:" + post.id, title, list => header.after(list)));
    const firstMatch = head ? post : replies[0] || post;
    const preview = element("div", "topic-preview", (snapshot.nodes.get(firstMatch.nodeId)?.titleForBoard || firstMatch.author)
      + " · " + shortDate.format(firstMatch.createdAt) + (firstMatch === post ? "" : "　" + excerpt(firstMatch)));
    preview.title = timestamp(firstMatch.createdAt);
    const content = element("div", "topic-body");
    article.append(header, preview, content);
    function display(open) {
      toggle.setAttribute("aria-expanded", String(open));
      preview.hidden = open;
      content.hidden = !open;
      if (!open && detail && content.contains(detail.body)) closeDetails();
      if (!open || content.childElementCount) return;
      content.append(message(post, filtering && head, !head));
      if (replies.length) {
        const list = element("div", "replies");
        const rows = element("div", "");
        paginate(list, rows, replies, reply => message(reply, filtering), post.id);
        list.append(rows);
        content.append(list);
      }
    }
    toggle.onclick = () => {
      if (panel && header.contains(panel.button)) closeMembers();
      expanded.set(post.id, content.hidden);
      display(content.hidden);
    };
    display(expanded.get(post.id) ?? (filtering || first));
    return article;
  }

  function message(post, match, contextOnly = false) {
    const reply = post.id !== post.threadId;
    const body = element("div", (reply ? "reply" : "post") + (match ? " match" : "") + (contextOnly ? " context" : ""));
    body.dataset.id = post.id;
    const bubble = element("div", "board-bubble");
    const meta = element("div", "board-meta");
    const author = snapshot.nodes.get(post.nodeId);
    const by = author ? agentLink(author, "author") : element("span", "author", post.author);
    const time = element("time", "", shortDate.format(post.createdAt));
    time.title = timestamp(post.createdAt);
    time.dateTime = new Date(post.createdAt).toISOString();
    const stamp = element("span", "board-stamp");
    const tag = contextOnly ? t("Original post · context only", "原帖 · 仅供参考")
      : reply ? t("Reply", "回复") : t("Post", "主帖");
    stamp.append(element("span", contextOnly ? "context-label" : "", tag), time);
    const button = element("button", "show-relations");
    stateButton(button, false);
    button.onclick = () => {
      if (detail?.body === body) closeDetails(true);
      else viewDetails(body, post);
    };
    const actor = element("div", "board-actor");
    actor.append(by, stamp);
    meta.append(actor, button);
    bubble.append(meta, element("div", "board-text", post.text));
    if (agent && match) {
      const labels = [];
      if (mode.value === "subscriptions")
        labels.push(reply ? t("Following discussion replies", "已订阅讨论回复") : t("Following channel posts", "已订阅频道新主帖"));
      else if (mode.value === "read") {
        const item = history.reads.get(post.id);
        labels.push((item.partial ? t("Last retrieved a preview or excerpt", "最近一次取回了预览或片段")
          : t("Last retrieved the full message", "最近一次取回了完整消息")) + " · " + timestamp(item.at));
      } else if (mode.value === "inbox") {
        const item = history.notices.get(post.id);
        labels.push(info.inbox.label, kinds[item.kind], timestamp(item.at));
      } else {
        if (post.nodeId === agent.id) labels.push(info.posts.label);
        if (mentioned(post)) labels.push(info.mentioned.label);
        if (history?.notices.has(post.id)) labels.push(info.inbox.label);
        if (history?.reads.has(post.id)) labels.push(info.read.label);
      }
      bubble.append(element("div", "receipt", labels.join(" · ")));
    }
    if (post.silent) bubble.append(element("div", "recipient-list", t("Silent post · no notifications", "静默发布 · 不发送通知")));
    body.append(bubble);
    return body;
  }

  function stateButton(button, open) {
    button.setAttribute("aria-expanded", String(open));
    button.title = open ? t("Close message activity", "关闭消息去向") : info.relations.label;
    button.setAttribute("aria-label", button.title);
    if (open) button.setAttribute("aria-controls", "relations");
    else button.removeAttribute("aria-controls");
    button.replaceChildren(icon(open ? "close" : "route"), open ? t("Close", "收起") : t("Activity", "去向"));
  }

  function closeDetails(restore = false) {
    if (!detail) return;
    const { button, pane, body } = detail;
    detail = null;
    pane.remove();
    work.classList.remove("paired");
    body.classList.remove("selected");
    stateButton(button, false);
    if (restore) {
      button.focus({ preventScroll: true });
      button.scrollIntoView({ block: "nearest" });
    }
  }

  function positionPane() {
    if (!detail || !work.clientWidth) return;
    const { pane, body } = detail;
    const wide = work.clientWidth >= 700;
    work.classList.toggle("paired", wide);
    const parent = wide ? work : body;
    if (pane.parentElement === parent) return;
    const focused = pane.contains(document.activeElement) && document.activeElement;
    parent.append(pane);
    if (focused) {
      focused.focus({ preventScroll: true });
      focused.scrollIntoView({ block: "nearest" });
    }
  }
  new ResizeObserver(positionPane).observe(work);

  function viewDetails(body, post, proofId, restore = false) {
    closeMembers();
    closeDetails();
    const button = body.querySelector(".show-relations");
    const pane = relations(snapshot, post, messages.get(post.threadId), proofId);
    detail = { body, post, button, pane, loaded: snapshot.activity.size };
    body.classList.add("selected");
    stateButton(button, true);
    positionPane();
    if (!restore) {
      const close = pane.querySelector("#close-relations");
      close.focus({ preventScroll: true });
      button.scrollIntoView({ block: "nearest" });
      pane.scrollIntoView({ block: "nearest" });
      if (proofId) pane.querySelector(".proof-row")?.scrollIntoView({ block: "nearest" });
    }
  }

  function openMessage(postId, proofId) {
    const post = messages.get(postId);
    if (!post || !messages.has(post.threadId)) return;
    agent = null;
    channel.value = post.channel;
    search.value = "";
    show({ jumpTo: post });
    const body = feed.querySelector(".topic-body [data-id=\"" + CSS.escape(postId) + "\"]");
    viewDetails(body, post, proofId);
  }

  function resume(force = false) {
    const redraw = force || (usesHistory() && snapshot.activity.get(agent.id) !== history?.record);
    if (!redraw && (!detail || detail.loaded === snapshot.activity.size)) return;
    const post = detail?.post, top = feed.scrollTop;
    const proof = detail?.pane.querySelector(".proof-toggle[aria-expanded=true]")?.dataset.agent;
    const offset = detail?.pane.scrollTop;
    if (redraw) show({ preserve: true, jumpTo: post });
    if (post) {
      const body = feed.querySelector(".topic-body [data-id=\"" + CSS.escape(post.id) + "\"]");
      if (body) {
        viewDetails(body, post, proof, true);
        detail.pane.scrollTop = offset;
        feed.scrollTop = top;
      }
    }
  }

  channel.onchange = target.onchange = kind.onchange = search.oninput = () => show();
  mode.onchange = applyMode;
  jump.onclick = () => locate(agent.id);
  clear.onclick = () => {
    agent = null;
    show();
    search.focus();
  };
  container.addEventListener("keydown", e => {
    if (e.key !== "Escape" || (!detail && !panel)) return;
    e.preventDefault();
    if (detail) closeDetails(true);
    else closeMembers(true);
  });
  return { render, openAgent, openMessage, resume, channelMembers };
}
