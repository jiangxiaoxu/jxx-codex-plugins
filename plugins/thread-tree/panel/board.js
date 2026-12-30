function createBoard(container, t, locate, loadActivity) {
  function element(tag, className, text = "") {
    const node = document.createElement(tag);
    node.className = className;
    node.textContent = text;
    return node;
  }

  const tools = element("div", "board-tools");
  const channel = element("select", "");
  channel.id = "channel-filter";
  channel.setAttribute("aria-label", t("Channel", "频道"));
  const search = element("input", "");
  search.id = "board-search";
  search.type = "search";
  search.maxLength = 256;
  search.placeholder = t("Posts or authors", "搜索消息或作者");
  search.setAttribute("aria-label", t("Search posts or authors", "搜索消息或作者"));
  const clear = element("button", "");
  clear.id = "clear-author";
  const filters = element("div", "agent-filters");
  const tabs = element("div", "agent-modes");
  for (const [mode, label] of Object.entries({
    posts: t("Posts", "发言"), subscriptions: t("Following", "当前订阅"), inbox: t("Notifications", "收到的通知"),
  })) {
    const button = element("button", "", label);
    button.id = "mode-" + mode;
    button.onclick = () => openAgent(agent.id, mode);
    tabs.append(button);
  }
  const target = element("select", "");
  target.id = "subscription-target";
  target.setAttribute("aria-label", t("Subscription target", "订阅目标"));
  const kind = element("select", "");
  kind.id = "notice-kind";
  kind.setAttribute("aria-label", t("Notification source", "通知来源"));
  const kinds = {
    "": t("All notifications", "全部通知"), subscription: t("Subscription", "订阅通知"),
    named: t("Named recipient", "含点名"), unknown: t("Unknown source", "来源未知"),
  };
  for (const [key, name] of Object.entries(kinds)) kind.add(new Option(name, key));
  filters.append(clear, tabs, target, kind);
  const bar = element("div", "board-summary");
  const summary = element("span", "");
  summary.setAttribute("role", "status");
  const feed = element("div", "board-feed");
  tools.append(channel, search, filters);
  container.append(tools, bar, feed);

  const date = new Intl.DateTimeFormat(t("en", "zh-CN"), { dateStyle: "short", timeStyle: "short" });
  function timestamp(ms) {
    return Number.isFinite(new Date(ms).getTime()) ? date.format(ms) : "—";
  }
  const states = {
    missing: t("No local board database found.", "未找到本地 Board 数据库。"),
    unavailable: t("Could not read the board. Refresh to try again.", "无法读取 Board，请刷新重试。"),
    partial: t("Some board data could not be read.", "部分 Board 数据无法读取。"),
    tooLarge: t("The board exceeded the snapshot size limit.", "Board 数据超出快照大小限制。"),
  };
  let snapshot;
  let topics = [];
  let agent, mode, loading, error;
  let received = new Map();
  const expanded = new Set();

  function render(data) {
    const same = data.rootId === snapshot?.rootId;
    const previous = same ? channel.value : "";
    if (!same) { search.value = ""; expanded.clear(); }
    agent = same && agent ? data.nodes.get(agent.id) : null;
    loading = error = null;
    snapshot = data;
    channel.replaceChildren(new Option(t("All channels", "全部频道"), ""));
    for (const { name, description } of data.channels) {
      const option = new Option("#" + name, name, false, name === previous);
      option.title = description || name;
      channel.append(option);
    }
    channel.disabled = !data.channels.length;
    search.disabled = !data.posts.length;

    // The storage layer returns messages in chronological order, including ties.
    const byId = new Map();
    for (const post of data.posts) {
      if (post.id === post.threadId) byId.set(post.id, { post, replies: [] });
    }
    data.posts.forEach((post, index) => {
      const topic = byId.get(post.threadId);
      if (!topic) return;
      if (post.id !== post.threadId) topic.replies.push(post);
      topic.last = index;
    });
    topics = Array.from(byId.values()).sort((a, b) => b.last - a.last);
    if (agent) targets();
    show(same);
  }

  function targets() {
    const sub = snapshot.subscriptions?.get(agent.id);
    const selected = target.value;
    target.replaceChildren(new Option(t("All subscriptions", "全部订阅"), ""));
    for (const name of sub?.channels || [])
      target.add(new Option(t("New posts", "频道主帖") + " · #" + name, "c:" + name));
    const threads = new Set(sub?.threads);
    for (const {post} of topics) {
      if (!threads.delete(post.id)) continue;
      const preview = post.text.replace(/\s+/g, " ").trim().slice(0, 70);
      target.add(new Option(t("Replies", "讨论回复") + " · #" + post.channel + " · " + preview, "t:" + post.id));
    }
    for (const id of threads) target.add(new Option(t("Missing thread", "讨论不可用") + " · " + id, "t:" + id));
    target.value = selected;
    if (target.selectedIndex < 0) target.selectedIndex = 0;
  }

  async function openAgent(id, next) {
    agent = snapshot.nodes.get(id);
    mode = next;
    channel.value = search.value = target.value = kind.value = "";
    targets();
    error = null;
    if (mode !== "inbox" || snapshot.activity.has(id)) return show();
    if (loading === id) return show();
    const current = snapshot;
    loading = id;
    show();
    try {
      const [record] = await loadActivity([id]);
      if (record.unavailable) throw new Error(t("No readable history for this agent.", "无法读取该节点的记录。"));
    } catch (e) {
      if (current === snapshot && agent?.id === id) error = e.message;
    } finally {
      if (current === snapshot && loading === id) {
        loading = null;
        if (mode === "inbox" && agent?.id === id) show();
      }
    }
  }

  function agentFilter() {
    filters.hidden = !agent;
    if (!agent) return () => true;
    clear.replaceChildren(element("span", "", agent.titleForBoard));
    clear.title = t("Clear agent filter", "取消节点筛选") + " · " + agent.titleForBoard;
    clear.setAttribute("aria-label", clear.title);
    for (const button of tabs.children) button.setAttribute("aria-pressed", button.id === "mode-" + mode);
    target.hidden = mode !== "subscriptions";
    kind.hidden = mode !== "inbox";
    if (mode === "posts") return post => post.nodeId === agent.id;
    const note = text => feed.append(element("div", "board-notice", text));
    if (mode === "subscriptions") {
      const sub = snapshot.subscriptions?.get(agent.id);
      if (!sub) {
        note(!snapshot.subscriptions ? t("Subscription data unavailable.", "暂无订阅数据。")
          : t("No current subscriptions.", "没有当前订阅。"));
        return null;
      }
      note(t("Current channel posts and discussion replies. This history can predate the subscription.",
        "频道订阅对应主帖，讨论订阅对应回复。这里包含订阅前的内容，实际送达请看「收到的通知」。"));
      const channels = new Set(sub.channels), threads = new Set(sub.threads);
      return post => post.id === post.threadId
        ? channels.has(post.channel) && (!target.value || target.value === "c:" + post.channel)
        : threads.has(post.threadId) && (!target.value || target.value === "t:" + post.threadId);
    }

    const record = snapshot.activity.get(agent.id);
    if (!record) {
      if (loading === agent.id) note(t("Reading recorded notifications…", "正在读取通知记录…"));
      else {
        if (error) note(error);
        const retry = element("button", "", error ? t("Retry", "重试") : t("Read notifications", "读取通知"));
        retry.id = "retry-inbox";
        retry.onclick = () => openAgent(agent.id, "inbox");
        feed.append(retry);
      }
      return null;
    }
    const messages = new Map(snapshot.posts.map(post => [post.id, post]));
    received = new Map();
    for (const item of record.items) {
      const post = messages.get(item.id);
      if (post && post.threadId === item.threadId && post.nodeId !== agent.id)
        received.set(item.id, { kind: snapshot.notifyKind(post, agent), at: item.receivedAt });
    }
    note(t("Recorded previews linked to full Board messages. A named recipient may also be subscribed.",
      "记录中收到的是通知预览，下方展示对应的 Board 全文。被点名时也可能同时订阅。"));
    if (record.partial || received.size !== record.items.length)
      note(t("Some history or Board messages could not be matched.", "部分历史记录或 Board 消息无法核对。"));
    return post => received.has(post.id) && (!kind.value || received.get(post.id).kind === kind.value);
  }

  function show(preserve = false) {
    const scroll = preserve ? feed.scrollTop : 0;
    const page = preserve ? bar.querySelector("select")?.selectedIndex : 0;
    feed.replaceChildren();
    const warning = states[snapshot.state];
    if (warning) feed.append(element("div", "board-notice", warning));
    const info = snapshot.channels.find(item => item.name === channel.value);
    if (info?.description) feed.append(element("div", "board-description", info.description));

    const include = agentFilter();
    if (!include) { bar.hidden = true; return; }
    const query = search.value.trim().toLowerCase();
    const filtering = !!(query || agent);
    const matches = post => include(post) &&
      (!query || post.text.toLowerCase().includes(query) || post.author.toLowerCase().includes(query));
    const results = [];
    let count = 0;
    for (const { post, replies } of topics) {
      if (channel.value && channel.value !== post.channel) continue;
      const head = matches(post);
      const visible = filtering ? replies.filter(matches) : replies;
      const threadContext = agent && mode === "subscriptions" && !query &&
        (!target.value || target.value === "t:" + post.id) && snapshot.subscriptions.get(agent.id).threads.includes(post.id);
      if (!head && !visible.length && !threadContext) continue;
      count += Number(head) + visible.length;
      results.push({ post, head, replies: visible, total: replies.length });
    }
    const prefix = channel.value ? "" : t(`Channels ${snapshot.channels.length} · `, `${snapshot.channels.length} 个频道 · `);
    summary.textContent = prefix + t(
      `Discussions ${results.length} · ${filtering ? "Matches" : "Messages"} ${count} · Latest first`,
      `${results.length} 个讨论 · ${filtering ? "命中 " : ""}${count} 条消息 · 最近活动优先`
    );
    bar.replaceChildren(summary);
    bar.hidden = !snapshot.channels.length;
    if (!results.length && (!warning || snapshot.channels.length)) {
      const empty = filtering ? t("No matching messages.", "没有匹配的消息。")
        : channel.value ? t("This channel has no messages.", "此频道暂无消息。")
        : t("No board messages in this thread.", "此线程暂无 Board 消息。");
      feed.append(element("p", "empty", empty));
    }
    const list = element("div", "discussions");
    feed.append(list);
    paginate(bar, list, results, item => discussion(item, filtering), page ?? 0);
    feed.scrollTop = scroll;
  }

  // Anchor reply pages at the newest message, keeping each page chronological.
  function paginate(host, list, items, build, page) {
    const size = 20;
    if (items.length <= size) {
      list.replaceChildren(...items.map(build));
      return;
    }
    const replies = page === undefined;
    const pages = Math.ceil(items.length / size);
    const controls = element("div", "board-pages");
    const prev = element("button", "", "‹");
    const select = element("select", "");
    const next = element("button", "", "›");
    prev.setAttribute("aria-label", t("Previous page", "上一页"));
    next.setAttribute("aria-label", t("Next page", "下一页"));
    select.setAttribute("aria-label", replies ? t("Reply page", "回复页码") : t("Discussion page", "讨论页码"));
    for (let i = 0; i < pages; i++) select.add(new Option(`${i + 1} / ${pages}`, String(i)));
    controls.append(prev, select, next);
    host.append(controls);
    function display(index) {
      const start = replies ? items.length - (pages - index) * size : index * size;
      list.replaceChildren(...items.slice(Math.max(0, start), start + size).map(build));
      select.selectedIndex = index;
      prev.disabled = index === 0;
      next.disabled = index === pages - 1;
      if (!replies) feed.scrollTop = 0;
    }
    prev.onclick = () => display(select.selectedIndex - 1);
    next.onclick = () => display(select.selectedIndex + 1);
    select.onchange = () => display(select.selectedIndex);
    display(Math.min(page ?? pages - 1, pages - 1));
  }

  function discussion({ post, head, replies, total }, filtering) {
    const article = element("article", "discussion");
    article.dataset.id = post.id;
    article.append(message(post, "post", filtering && head));
    if (!replies.length) return article;

    const toggle = element("button", "toggle-replies");
    const count = replies.length === total ? total : `${replies.length}/${total}`;
    toggle.textContent = t(count === 1 ? "1 reply" : `${count} replies`, `${count} 条回复`) + " · " + timestamp(replies.at(-1).createdAt);
    const list = element("div", "replies");
    article.append(toggle, list);
    function display(open) {
      toggle.setAttribute("aria-expanded", String(open));
      list.hidden = !open;
      if (open && !list.childElementCount) {
        const rows = element("div", "");
        paginate(list, rows, replies, reply => message(reply, "reply", filtering));
        list.append(rows);
      }
    }
    toggle.onclick = () => {
      if (!filtering) {
        if (list.hidden) expanded.add(post.id);
        else expanded.delete(post.id);
      }
      display(list.hidden);
    };
    display(filtering || expanded.has(post.id));
    return article;
  }

  function message(post, className, match) {
    const body = element("div", className + (match ? " match" : ""));
    body.dataset.id = post.id;
    const meta = element("div", "board-meta");
    if (className === "post") meta.append(element("span", "board-channel", "#" + post.channel));
    const canLocate = !!post.nodeId;
    const by = element(canLocate ? "button" : "span", canLocate ? "author locate" : "author", post.author);
    if (canLocate) {
      by.title = t("Locate in agent tree", "在派发树中定位") + " " + post.author;
      by.setAttribute("aria-label", by.title);
      by.dataset.path = post.author;
      by.onclick = () => locate(post.nodeId);
    }
    const time = element("time", "", timestamp(post.createdAt));
    if (time.textContent !== "—") time.dateTime = new Date(post.createdAt).toISOString();
    meta.append(by);
    if (agent && mode === "inbox" && match) {
      const notice = received.get(post.id);
      meta.append(element("span", "receipt", kinds[notice.kind] + " · " + t("Received ", "收到于 ") + timestamp(notice.at)));
    }
    meta.append(time);
    body.append(meta, element("div", "board-text", post.text));
    return body;
  }

  channel.onchange = target.onchange = kind.onchange = search.oninput = () => show();
  clear.onclick = () => {
    agent = null;
    show();
    search.focus();
  };

  return { render, openAgent };
}
