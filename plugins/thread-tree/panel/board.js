function createBoard(container, t, locate, loadActivity, help, openTimeline) {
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
  const modes = ["posts", "subscriptions", "inbox", "read"];
  const info = help.board;
  for (const mode of modes) {
    const button = element("button", "", info[mode].label);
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
    "": t("All notifications", "全部通知"), subscription: info.subscription.label,
    named: info.named.label, unknown: info.unknown.label,
  };
  for (const [key, name] of Object.entries(kinds)) kind.add(new Option(name, key));
  filters.append(clear, tabs, target, kind);
  const bar = element("div", "board-summary");
  const summary = element("span", "");
  summary.setAttribute("role", "status");
  const feed = element("div", "board-feed");
  tools.append(channel, search, filters);
  const targetKey = () => target.value.startsWith("c:") ? "channel" : target.value ? "thread" : "subscriptions";
  const noticeKey = () => kind.value || "inbox";
  const hint = help.hints("board", info, () => {
    if (!agent) return search.value.trim() ? "matches" : "all";
    if (mode === "subscriptions") return targetKey();
    return mode === "inbox" ? noticeKey() : mode;
  }, [
    ...modes.map((name, i) => [tabs.children[i], name]),
    [clear, "clear"], [channel, "all"], [search, "matches"],
    [target, () => target.value ? targetKey() : "targets"], [kind, noticeKey],
  ]);
  container.append(tools, hint.box, bar, feed);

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
  let history = new Map();
  const relations = createMessageDetails(t, locate, openTimeline, timestamp);
  const expanded = new Set();

  function render(data) {
    const same = data.rootId === snapshot?.rootId;
    const previous = same ? channel.value : "";
    if (!same) { search.value = ""; expanded.clear(); }
    agent = same && agent ? data.nodes.get(agent.id) : null;
    loading = error = null;
    snapshot = data;
    channel.replaceChildren(new Option(t("All channels", "全部频道") + " (" + data.channels.length + ")", ""));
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
    target.replaceChildren(new Option(info.targets.label +
      (sub ? " (" + (sub.channels.length + sub.threads.length) + ")" : ""), ""));
    for (const name of sub?.channels || [])
      target.add(new Option(info.channel.label + " · #" + name, "c:" + name));
    const threads = new Set(sub?.threads);
    for (const {post} of topics) {
      if (!threads.delete(post.id)) continue;
      const preview = post.text.replace(/\s+/g, " ").trim().slice(0, 70);
      target.add(new Option(info.thread.label + " · #" + post.channel + " · " + post.author + " · " + preview, "t:" + post.id));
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
    if ((mode !== "inbox" && mode !== "read") || snapshot.activity.has(id)) return show();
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
        if ((mode === "inbox" || mode === "read") && agent?.id === id) show();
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
      const channels = new Set(sub.channels), threads = new Set(sub.threads);
      return post => post.id === post.threadId
        ? channels.has(post.channel) && (!target.value || target.value === "c:" + post.channel)
        : threads.has(post.threadId) && (!target.value || target.value === "t:" + post.threadId);
    }

    const record = snapshot.activity.get(agent.id);
    if (!record) {
      if (loading === agent.id) note(t("Loading this agent’s history…", "正在读取该节点的历史记录…"));
      else {
        if (error) note(error);
        const retry = element("button", "", error ? t("Retry", "重试") : t("Load agent history", "读取该节点历史"));
        retry.id = "retry-inbox";
        retry.onclick = () => openAgent(agent.id, mode);
        feed.append(retry);
      }
      return null;
    }
    const messages = new Map(snapshot.posts.map(post => [post.id, post]));
    history = new Map();
    let skipped = 0;
    const reads = mode === "read";
    for (const item of reads ? (record.reads || []) : record.items) {
      const post = messages.get(item.id);
      if (!post || post.threadId !== item.threadId || (!reads && post.nodeId === agent.id)) {
        skipped++;
        continue;
      }
      if (reads) {
        // The Board shows each matching message once. The timeline lists each retrieval.
        const latest = history.get(post.id);
        if (!latest || latest.at <= item.at) history.set(post.id, item);
      } else history.set(post.id, { kind: snapshot.notifyKind(post, agent), at: item.receivedAt });
    }
    if (record.partial || skipped)
      note(t("Some history or Board messages could not be matched.", "部分历史记录或 Board 消息无法核对。"));
    return post => history.has(post.id) && (reads || !kind.value || history.get(post.id).kind === kind.value);
  }

  function show(preserve = false) {
    hint.update();
    const scroll = preserve ? feed.scrollTop : 0;
    const page = preserve ? bar.querySelector("select")?.selectedIndex : 0;
    feed.replaceChildren();
    const warning = states[snapshot.state];
    if (warning) feed.append(element("div", "board-notice", warning));
    const channelInfo = snapshot.channels.find(item => item.name === channel.value);
    if (channelInfo?.description) feed.append(element("div", "board-description", channelInfo.description));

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
    const messages = count + (filtering ? " matching" : "") + (count === 1 ? " message" : " messages");
    const discussions = results.length + (results.length === 1 ? " discussion" : " discussions");
    summary.textContent = t(messages + " in " + discussions + " · Latest activity first",
      `${results.length} 个讨论中有 ${count} 条${filtering ? "匹配" : ""}消息 · 最近活动优先`);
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
    article.append(message(post, post, filtering && head, !head));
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
        paginate(list, rows, replies, reply => message(reply, post, filtering));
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

  function message(post, original, match, contextOnly = false) {
    const className = post === original ? "post" : "reply";
    const body = element("div", className + (match ? " match" : ""));
    body.dataset.id = post.id;
    const meta = element("div", "board-meta");
    if (contextOnly) meta.append(element("span", "context-label", t("Original post · context only", "原帖 · 仅供参考")));
    const canLocate = !!post.nodeId;
    const by = element(canLocate ? "button" : "span", canLocate ? "author locate" : "author",
      snapshot.nodes.get(post.nodeId)?.titleForBoard || post.author);
    if (canLocate) {
      by.title = t("Locate in agent tree", "在派发树中定位") + " " + post.author;
      by.setAttribute("aria-label", by.title);
      by.dataset.path = post.author;
      by.onclick = () => locate(post.nodeId);
    }
    const time = element("time", "", timestamp(post.createdAt));
    if (time.textContent !== "—") time.dateTime = new Date(post.createdAt).toISOString();
    meta.append(by);
    if (post === original) meta.append(t("posted in", "发布到"), element("span", "board-channel", "#" + post.channel));
    else if (post.nodeId && post.nodeId === original.nodeId) meta.append(t("replied to its own post", "回复了自己的主帖"));
    else meta.append(t("replied to a post by ", "回复了 ") +
      (snapshot.nodes.get(original.nodeId)?.titleForBoard || original.author) + t("", " 的主帖"));
    const details = element("button", "show-relations", info.relations.label);
    details.onclick = () => relations(snapshot, post, original);
    meta.append(details);
    meta.append(time);
    body.append(meta);
    if (agent && match && (mode === "inbox" || mode === "read")) {
      const event = history.get(post.id);
      const action = mode === "inbox" ? t(" received a notification", " 收到通知") + " · " + kinds[event.kind]
        : event.partial ? t(" last retrieved a preview or excerpt", " 最近一次取回了预览或片段")
          : t(" last retrieved the full message", " 最近一次取回了完整消息");
      body.append(element("div", "receipt", agent.titleForBoard + action + " · " + timestamp(event.at)));
    } else if (post.notifiedPaths?.length || post.silent) {
      const text = post.silent ? t("Silent post · no notifications", "静默发布 · 不发送通知")
        : t("Named by sender · ", "点名通知 · ") + post.notifiedPaths.join(", ");
      body.append(element("div", "recipient-list", text));
    }
    body.append(element("div", "board-text", post.text));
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

// Relationship lists use only the selected Board and the histories the user already loaded.
function createMessageDetails(t, locate, openTimeline, timestamp) {
  const $ = id => document.getElementById(id);
  const dialog = $("relations");
  $("close-relations").onclick = () => dialog.close();
  $("relation-timeline").onclick = () => {
    dialog.close();
    openTimeline();
  };

  function person(node, path, detail) {
    const wrapper = document.createElement("div");
    const link = document.createElement(node ? "button" : "span");
    link.textContent = node?.titleForBoard || path;
    if (node) {
      link.title = t("Locate in tree", "在派发树中定位") + " · " + node.id;
      link.onclick = () => { dialog.close(); locate(node.id); };
    }
    wrapper.append(link);
    if (detail) wrapper.append(" · " + detail);
    return wrapper;
  }

  return (data, post, original) => {
    const reply = post !== original;
    $("relation-topic").textContent = "#" + post.channel + " · " + post.text;
    $("relation-sent").replaceChildren(person(data.nodes.get(post.nodeId), post.author, timestamp(post.createdAt)));
    $("relation-reply-label").hidden = $("relation-reply").hidden = !reply;
    if (reply) $("relation-reply").replaceChildren(person(data.nodes.get(original.nodeId), original.author,
      original.text.length > 100 ? original.text.slice(0, 100) + "…" : original.text));
    const named = $("relation-named");
    named.replaceChildren(...(post.notifiedPaths || []).map(path => person(data.nodeAt(path, post.createdAt), path)));
    if (!named.childElementCount) named.textContent = post.silent ? t("Silent post", "静默发布")
      : post.notifiedPaths ? t("No one named", "未点名") : t("Unavailable", "无点名记录可查");

    const delivered = [], reads = [], channelSubs = [], threadSubs = [];
    let loaded = 0, partial = 0;
    const matches = item => item.id === post.id && item.threadId === post.threadId;
    for (const node of data.nodes.values()) {
      const sub = data.subscriptions?.get(node.id);
      if (sub?.channels.includes(post.channel)) channelSubs.push(person(node));
      if (sub?.threads.includes(post.threadId)) threadSubs.push(person(node));
      const record = data.activity.get(node.id);
      if (!record || record.unavailable) continue;
      loaded++;
      if (record.partial) partial++;
      const notice = record.items.find(matches);
      if (notice && post.nodeId !== node.id) delivered.push(person(node, null, timestamp(notice.receivedAt)));
      const fetched = record.reads?.filter(matches);
      if (fetched?.length) {
        const parts = fetched.filter(item => item.partial).length;
        const full = fetched.length - parts;
        const counts = [];
        if (full) counts.push(t("Full message × " + full, "完整消息 " + full + " 次"));
        if (parts) counts.push(t("Preview or excerpt × " + parts, "预览或片段 " + parts + " 次"));
        reads.push(person(node, null, counts.join(" · ")));
      }
    }
    const coverage = !loaded ? "none" : partial || loaded < data.nodes.size ? "partial" : "complete";
    for (const [id, entries] of [["relation-delivered", delivered], ["relation-read", reads]]) {
      const row = $(id);
      row.dataset.coverage = coverage;
      row.replaceChildren(...entries);
      if (!entries.length) row.textContent = !loaded ? t("History not loaded", "尚未读取节点历史")
        : t("No evidence in loaded histories", "已读取的记录中未找到");
    }
    const channel = [t("Following posts in #", "当前订阅频道主帖 · #") + post.channel, channelSubs];
    const discussion = [t("Following replies here", "当前订阅本讨论的回复"), threadSubs];
    function subscribers(labelId, rowId, [title, list]) {
      $(labelId).textContent = title;
      $(rowId).replaceChildren(...list);
      if (!list.length) $(rowId).textContent = data.subscriptions
        ? t("None in this tree", "这棵树中暂无订阅者") : t("Unavailable", "订阅信息不可用");
    }
    subscribers("relation-target", "relation-followers", reply ? discussion : channel);
    subscribers("other-target", "other-followers", reply ? channel : discussion);
    const count = loaded + "/" + data.nodes.size;
    $("relation-coverage").textContent = t("Checked " + count + " agents for deliveries and tool reads.",
      "已核对 " + count + " 个节点的送达和工具读取记录。") +
      (partial ? t(" " + partial + " histories are incomplete.", "其中 " + partial + " 个节点的历史不完整。") : "");
    $("relation-timeline").hidden = loaded === data.nodes.size;
    dialog.showModal();
    dialog.querySelector(".relation-body").scrollTop = 0;
  };
}
