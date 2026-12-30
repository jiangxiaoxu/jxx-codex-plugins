const glyphs = {
  branch: "M5 8v8q0 4 4 4h7M5 8q0 3 4 3h7M2 2h6v6H2zM16 8h6v6h-6zM16 17h6v6h-6z",
  right: "M9 5l7 7-7 7",
  chat: "M5 4h14a2 2 0 012 2v10a2 2 0 01-2 2h-9l-6 4v-4a2 2 0 01-1-2V6a2 2 0 012-2z",
  bell: "M5 10a7 7 0 0 1 14 0c0 5 2 6 2 7H3c0-1 2-2 2-7M10 21h4",
  focus: "M8 3H3v5m13-5h5v5M3 16v5h5m8 0h5v-5M9 9h6v6H9z",
  info: "M21 12a9 9 0 1 1-18 0 9 9 0 1 1 18 0M12 11v5M12 7.5v.2",
  members: "M14 20v-2a5 5 0 0 0-5-5H7a5 5 0 0 0-5 5v2M11.5 7a3.5 3.5 0 1 1-7 0 3.5 3.5 0 1 1 7 0M16 4a3.5 3.5 0 0 1 0 6.8M17 13a5 5 0 0 1 5 5v2",
  route: "M4 12h3c6 0 4-7 10-7h3M16 1l4 4-4 4M7 12c6 0 4 7 10 7h3m-4-4 4 4-4 4",
  close: "M6 6l12 12M18 6 6 18",
};

function icon(name) {
  const svg = document.createElementNS("http://www.w3.org/2000/svg", "svg");
  const path = document.createElementNS(svg.namespaceURI, "path");
  path.setAttribute("d", glyphs[name]);
  svg.setAttribute("viewBox", "0 0 24 24");
  svg.setAttribute("aria-hidden", "true");
  svg.append(path);
  return svg;
}

(() => {
  const $ = id => document.getElementById(id);
  const host = window.parent;
  let lang = navigator.language;
  const t = (en, zh) => lang.startsWith("zh") ? zh : en;
  const pageSize = 40;
  let snapshot, board, timeline, root, focus, located, page = 0, beforeSearch;
  let nodes, authors, subscriptions, unassigned, dateFormat;
  const folded = new Set();
  const focusHistory = new Map();

  function el(tag, className, text) {
    const node = document.createElement(tag);
    if (className) node.className = className;
    if (text != null) node.textContent = text;
    return node;
  }

  function action(name, label, glyph) {
    const button = el("button", name);
    button.title = label;
    button.setAttribute("aria-label", label);
    if (glyph) button.append(icon(glyph));
    return button;
  }

  function time(ms, full = false) {
    if (!ms) return "—";
    const d = new Date(ms);
    if (full) return dateFormat.format(d);
    const part = n => String(n).padStart(2, "0");
    return part(d.getMonth() + 1) + "/" + part(d.getDate()) + " " + part(d.getHours()) + ":" + part(d.getMinutes());
  }

  function label(node) {
    if (node === root) return "/root";
    return node.path?.split("/").at(-1) || node.nickname || node.id.slice(-8);
  }

  function directory() {
    const query = $("thread-search").value.trim().toLowerCase();
    const filtered = snapshot.roots.filter(item => (!$("with-agents").checked || item.agentCount)
      && [item.title, item.cwd, item.id].some(value => value?.toLowerCase().includes(query)));
    $("thread-count").textContent = filtered.length === snapshot.roots.length
      ? filtered.length : filtered.length + " / " + snapshot.roots.length;
    const rows = filtered.map(item => {
      const li = el("li"), button = el("button");
      button.dataset.id = item.id;
      button.title = [item.title, item.cwd, item.id, time(item.updatedAt, true)].join("\n");
      const count = el("span", "count");
      count.append(icon("branch"), String(item.agentCount));
      count.title = t("Subagents", "子代理");
      const folder = el("span", "folder");
      folder.textContent = item.cwd?.split(/[\\/]/).filter(Boolean).at(-1) || item.id.slice(-8);
      button.append(el("span", "thread-name", item.title), folder, count);
      li.append(button);
      return li;
    });
    $("threads").replaceChildren(...rows);
    const selected = filtered.find(item => item.id === root?.id) ?? filtered[0];
    const empty = snapshot.roots.length
      ? t("No matching threads.", "没有匹配的线程。")
      : t("No unarchived threads.", "没有未归档的线程。");
    if (!selected) $("threads").append(el("li", "empty", empty));
    $("empty").textContent = empty;
    select(selected);
  }

  function select(item) {
    if (item) {
      for (const button of $("threads").querySelectorAll("button"))
        button.setAttribute("aria-current", button.dataset.id === item.id);
      if (item === root) return;
    }
    const changed = item?.id !== root?.id;
    const nextFocus = !changed && focus?.id;
    const top = $("tree-scroll").scrollTop;
    focusHistory.clear();
    if (changed) {
      setLevels(false);
      folded.clear();
      beforeSearch = null;
      located = null;
      page = 0;
      $("agent-search").value = "";
      $("only-branches").checked = false;
      showView("tree");
    }
    root = item;
    $("selection").hidden = !root;
    $("empty").hidden = !!root;
    if (!root) {
      setDirectory(true);
      $("workspace").classList.remove("viewing");
      $("tree").replaceChildren();
      $("trail").replaceChildren();
      nodes = authors = subscriptions = focus = null;
      const empty = {rootId: null, state: "ok", channels: [], posts: [], nodes: new Map(), activity: new Map()};
      board.render(empty);
      timeline.render(empty);
      return;
    }

    // Only the spawn edge defines parenthood. Agent paths are labels for Board lookups.
    root.path = "/root";
    nodes = new Map([[root.id, root]]);
    const queue = [root];
    authors = new Map();
    for (const node of queue) {
      node.children = snapshot.children.get(node.id) || [];
      node.depth = node === root ? 0 : nodes.get(node.parentId).depth + 1;
      node.size = 0;
      node.height = 0;
      node.posts = node.replies = 0;
      if (node.path) authors.set(node.path, authors.has(node.path) ? null : node);
      for (const child of node.children) {
        nodes.set(child.id, child);
        queue.push(child);
      }
    }
    for (const node of queue.reverse()) {
      node.titleForBoard = node.path || label(node);
      if (authors.get(node.path) === null) {
        const shortId = node.id.slice(0, 8) + "…" + node.id.slice(-8);
        node.disambiguation = node.nickname ? node.nickname + " · " + shortId : shortId;
        node.titleForBoard += " · " + node.disambiguation;
      }
      if (node === root) break;
      const parent = nodes.get(node.parentId);
      parent.size += node.size + 1;
      parent.height = Math.max(parent.height, node.height + 1);
    }
    focus = nodes.get(nextFocus) || root;
    if (changed && root.size > 80) {
      const initial = root.children.filter(child => child.size).slice(0, 2);
      for (const node of nodes.values())
        if (node !== root && node.size && !initial.includes(node)) folded.add(node.id);
    }

    const { state, posts, channels } = snapshot.board;
    const messages = posts.filter(post => post.rootId === root.id);
    const indexTargets = rows => rows
      ? new Map(rows.filter(s => s.rootId === root.id).map(s => [s.agentId, s])) : null;
    subscriptions = indexTargets(snapshot.board.subscriptions);
    // A reused agent path must not claim activity from before that agent existed.
    const paths = authors;
    function nodeAt(path, at) {
      const node = paths.get(path);
      if (node && !(node.createdAt && at < node.createdAt)) return node;
    }
    unassigned = 0;
    for (const post of messages) {
      const author = post.authorId ? nodes.get(post.authorId) : nodeAt(post.author, post.createdAt);
      post.nodeId = author?.id;
      if (!author) unassigned++;
      else if (post.threadId === post.id) author.posts++;
      else author.replies++;
    }
    $("show-levels").disabled = state !== "ok" && state !== "partial";
    root.activity ??= new Map();
    const selectedChannels = channels.filter(c => c.rootId === root.id);
    for (const c of selectedChannels) c.nodeId = nodeAt(c.author, c.createdAt)?.id;
    const data = {
      rootId: root.id, channels: selectedChannels, posts: messages, state, nodes, subscriptions, authors, nodeAt,
      optOuts: indexTargets(snapshot.board.optOuts), capturedAt: snapshot.capturedAt, activity: root.activity,
      notifyKind(post, node) {
        if (!node.path || !post.notifiedPaths) return "unknown";
        if (!post.notifiedPaths.includes(node.path)) return "subscription";
        return nodeAt(node.path, post.createdAt)?.id === node.id ? "named" : "unknown";
      },
    };
    board.render(data);
    timeline.render(data);
    $("tree-title").textContent = $("tree-title").title = root.title;
    $("project").textContent = $("project").title = root.cwd || root.id;
    $("post-count").textContent = state === "ok" ? messages.length : "—";
    $("tree-notice").hidden = state === "ok";
    $("tree-notice").textContent = state === "partial"
      ? t("Board counts are incomplete.", "Board 统计仅包含可读取的部分数据。")
      : t("Board data unavailable.", "Board 数据不可用。");
    renderTree();
    if (!$("levels").hidden) setLevels(!$("show-levels").disabled);
    $("tree-scroll").scrollTop = changed ? 0 : top;
  }

  function showView(name) {
    if (name !== "timeline") timeline.stop();
    for (const view of ["tree", "board", "timeline"]) {
      $(view + "-view").hidden = name !== view;
      $("show-" + view).setAttribute("aria-pressed", name === view);
    }
  }

  // Activity is loaded only from an explicit action. Never merge replies from an older snapshot.
  async function loadActivity(ids, source) {
    const owner = root;
    const records = owner.activity;
    const agentIds = ids.filter(id => !records.has(id));
    const found = new Map();
    if (agentIds.length) {
      const { results } = await transfer("thread_tree_activity", {
        rootId: owner.id, agentIds, through: snapshot.capturedAt,
      });
      if (owner !== root) throw new Error(t("Selection changed.", "线程已切换。"));
      for (const record of results) {
        if (!agentIds.includes(record.agentId)) continue;
        found.set(record.agentId, record);
        if (!record.unavailable) records.set(record.agentId, record);
      }
      // A manual read can finish after the user has moved to the other tab.
      if (source === board && !$("timeline-view").hidden) timeline.resume();
      if (source === timeline && !$("board-view").hidden) board.resume();
    }
    return ids.map(id => records.get(id) ?? found.get(id) ?? { agentId: id, unavailable: true, items: [], changes: [] });
  }

  function setFocus(node) {
    focusHistory.set(focus.id, {
      anchor: node.id, search: $("agent-search").value, branches: $("only-branches").checked, beforeSearch,
    });
    focus = node;
    folded.delete(focus.id);
    located = null;
    beforeSearch = null;
    $("agent-search").value = "";
    $("only-branches").checked = false;
    goTo(0);
  }

  function locate(id, scope = root, restore) {
    const node = nodes.get(id);
    if (!node) return;
    showView("tree");
    for (let n = focus; n !== scope; n = nodes.get(n.parentId)) focusHistory.delete(n.id);
    focusHistory.delete(scope.id);
    focus = scope;
    $("agent-search").value = restore?.search || "";
    $("only-branches").checked = !!restore?.branches;
    beforeSearch = restore?.beforeSearch;
    let branch = node;
    while (branch !== focus && branch.parentId !== focus.id) {
      branch = nodes.get(branch.parentId);
      folded.delete(branch.id);
    }
    located = node.id;
    renderTree(branch);
    const target = $("tree").querySelector(".located > .node .related");
    target?.focus({ preventScroll: true });
    target?.scrollIntoView({ block: "center" });
  }

  function trail() {
    const trail = $("trail");
    trail.hidden = focus === root;
    trail.replaceChildren();
    if (trail.hidden) return;
    for (let node = focus; node; node = nodes.get(node.parentId)) {
      const button = el("button", "crumb", label(node));
      if (node === root) button.id = "whole-tree";
      button.title = node.titleForBoard;
      if (node === focus) button.setAttribute("aria-current", "true");
      button.onclick = () => {
        const back = node !== focus && focusHistory.get(node.id);
        locate(back?.anchor || focus.id, node, back);
      };
      if (node !== focus) trail.prepend("›");
      trail.prepend(button);
    }
  }

  function row(node, open, match, search) {
    const li = el("li", node.size ? "branch" : "");
    li.dataset.id = node.id;
    li.classList.toggle("located", node.id === located);
    li.classList.toggle("matched", !!match);
    const line = el("div", "node");
    li.append(line);
    if (open !== null && node !== focus && !search) {
      const toggle = action("toggle", t("Toggle branch", "展开或折叠分支") + " " + label(node), "right");
      toggle.setAttribute("aria-expanded", open);
      line.append(toggle);
    } else {
      const marker = el("span", "marker");
      if (node === focus) marker.replaceChildren(icon("branch"));
      line.append(marker);
    }
    const parent = nodes.get(node.parentId);
    const source = parent && t("Delegated by ", "派发者 · ") + parent.titleForBoard;
    const identity = el("div", "node-identity");
    const related = action("related", [t("Related messages", "相关消息"), node.titleForBoard, source, node.id].filter(Boolean).join("\n"));
    const name = el("span", "name", label(node));
    if (node.disambiguation) name.append(el("small", "", node.disambiguation));
    let roleName = node === root ? t("Main", "主线程") : node.role;
    if (match && !name.textContent.toLowerCase().includes(search)) {
      const caption = match === node.id ? "ID" : match === node.nickname ? t("Nickname", "昵称")
        : match === node.role ? t("Role", "角色") : t("Path", "路径");
      name.append(el("small", "hit", caption + " · " + match));
      if (match === node.role) roleName = "";
    }
    related.append(name);
    identity.append(related);
    if (roleName) {
      const role = el("span", "role", roleName);
      role.dataset.role = node === root ? "root" : node.role;
      identity.append(role);
    }
    const inspect = action("inspect", t("Agent details", "节点详情") + " · " + node.titleForBoard, "info");
    inspect.setAttribute("aria-haspopup", "dialog");
    identity.append(inspect);
    if (node.size && node !== focus) {
      const focusButton = action("focus-branch", t("Focus branch", "聚焦分支") + " · " + label(node) +
        t(" · Descendants: ", " · 后代数 ") + node.size, "focus");
      focusButton.prepend(el("span", "descendants", "+" + node.size));
      identity.append(focusButton);
    }
    line.append(identity);
    function metric(name, title, icon, count) {
      const button = action(name, title + " · " + node.titleForBoard + " (" + count + ")", icon);
      button.append(String(count));
      return button;
    }
    const posts = node.posts + node.replies;
    const sub = subscriptions?.get(node.id);
    line.append(posts ? metric("posts", t("Board messages", "查看发言"), "chat", posts) : el("span", "blank-stat", "—"));
    line.append(sub ? metric("subscriptions", t("Current subscriptions", "查看当前订阅"), "bell",
      sub.channels.length + sub.threads.length) : el("span", "blank-stat", "—"));
    const date = el("time");
    const stamp = time(node.createdAt);
    if (node.createdAt) date.append(el("span", "day", stamp.slice(0, 6)), stamp.slice(6));
    else date.textContent = stamp;
    date.title = time(node.createdAt, true);
    line.append(date);
    return li;
  }

  function renderTree(reveal) {
    if (!root) return;
    trail();
    const search = $("agent-search").value.trim().toLowerCase();
    const matches = new Map(), visible = new Set();
    const subtree = [focus];
    const branchFilter = $("only-branches");
    branchFilter.disabled = !!search;
    const branchesOnly = !search && branchFilter.checked;
    const expandable = new Set();
    let branches = 0;
    for (const node of subtree) {
      for (const child of node.children) subtree.push(child);
      if (node === focus) continue;
      if (node.size) {
        branches++;
        if (!branchesOnly || node.children.some(child => child.size)) expandable.add(node);
      }
      const match = search && [node.nickname, node.role, node.id, node.path].find(v => v?.toLowerCase().includes(search));
      if (match) {
        matches.set(node, match);
        for (let a = node; a !== focus && !visible.has(a); a = nodes.get(a.parentId)) visible.add(a);
      }
    }

    const direct = search ? focus.children.filter(n => visible.has(n))
      : branchesOnly ? focus.children.filter(n => n.size) : focus.children;
    const pageCount = Math.ceil(direct.length / pageSize);
    if (reveal) page = Math.floor(direct.indexOf(reveal) / pageSize);
    page = Math.max(0, Math.min(page, pageCount - 1));
    const start = page * pageSize;
    $("pages").hidden = pageCount <= 1;
    if (pageCount > 1) {
      $("page").replaceChildren(...Array.from({length: pageCount}, (_, i) =>
        new Option((i * pageSize + 1) + "–" + Math.min((i + 1) * pageSize, direct.length) + " / " + direct.length, i)));
      $("page").value = page;
      $("prev").disabled = page === 0;
      $("next").disabled = page === pageCount - 1;
    }
    $("agent-count").textContent = focus === root ? root.size : focus.size + " / " + root.size;
    $("agent-count").title = focus === root ? t("All subagents", "全部子代理")
      : t("Subagents in this branch / entire tree", "当前分支下级数 / 全树下级数");
    let summary;
    if (search) {
      const count = matches.size === 1 ? "1 match" : matches.size + " matches";
      summary = t(count + " · ancestors included", "匹配 " + matches.size + " 个代理 · 保留上级路径");
    } else if (branchFilter.checked) {
      summary = t(direct.length + " of " + focus.children.length + " direct · " + branches + " branches",
        "直属分支 " + direct.length + " / " + focus.children.length + " · 共 " + branches + " 个分支");
    } else {
      const levels = focus.height === 1 ? "1 level" : focus.height + " levels";
      summary = t(direct.length + " direct · " + focus.size + " total · " + levels,
        "直属 " + direct.length + " 个 · 共 " + focus.size + " 个子代理 · 最深 " + focus.height + " 层");
    }
    $("tree-summary").textContent = (focus === root ? "" : t("Branch · ", "当前分支 · ")) + summary;
    $("expand-all").disabled = $("collapse-all").disabled = !expandable.size || !!search;
    const tree = $("tree");
    const first = row(focus, true, null, search);
    const queue = [[first, direct.slice(start, start + pageSize)]];
    for (const [parent, children] of queue) {
      const list = el("ul");
      for (const child of children) {
        if ((search && !visible.has(child)) || (branchesOnly && !child.size)) continue;
        const open = expandable.has(child) ? !!search || !folded.has(child.id) : null;
        const item = row(child, open, matches.get(child), search);
        list.append(item);
        if (open) queue.push([item, child.children]);
      }
      if (list.childElementCount) parent.append(list);
    }
    tree.replaceChildren(first);
    $("tree-empty").hidden = direct.length > 0;
    $("tree-empty").textContent = search ? t("No matching agents.", "没有匹配的代理。")
      : branchFilter.checked ? t("No direct agent has children.", "直属子代理均未继续派发。")
      : t("This thread has no unarchived subagents.", "该线程没有未归档的子代理。");
  }

  function setLevels(open) {
    $("levels").hidden = !open;
    $("show-levels").setAttribute("aria-expanded", open);
    if (!open) return;
    const rows = Array.from({length: root.height + 1}, () => ({
      count: 0, speakers: 0, subscribed: 0, posts: 0, replies: 0,
    }));
    for (const node of nodes.values()) {
      const row = rows[node.depth];
      row.count++;
      if (node.posts || node.replies) row.speakers++;
      if (subscriptions?.has(node.id)) row.subscribed++;
      row.posts += node.posts;
      row.replies += node.replies;
    }
    $("levels-scope").textContent = root.title + t(" · Entire tree", " · 完整派发树");
    $("level-rows").replaceChildren(...rows.map((row, i) => {
      const tr = el("tr");
      const ratio = row.speakers / row.count;
      const bar = el("span", "ratio");
      bar.style.setProperty("--share", (100 * ratio) + "%");
      const cell = el("td", "speakers");
      const percent = (100 * ratio).toFixed(ratio === 0 || ratio === 1 ? 0 : 1);
      cell.append(bar, String(row.speakers), el("small", "", percent + "%"));
      tr.append(el("th", "", i === 0 ? "/root" : t("Level " + i, "第 " + i + " 层")),
        el("td", "", row.count), cell, el("td", "", subscriptions ? row.subscribed : "—"),
        el("td", "", row.posts), el("td", "", row.replies));
      return tr;
    }));
    const notes = [];
    if (snapshot.board.state === "partial") notes.push(t("Only readable messages are counted.", "仅读取到部分 Board 数据。"));
    if (unassigned) notes.push(t(unassigned + " messages had no unique author match.", "有 " + unassigned + " 条消息无法唯一对应到节点，未计入表格。"));
    if (!subscriptions) notes.push(t("Subscription data unavailable.", "暂无订阅数据。"));
    $("unassigned").textContent = notes.join(" ");
    $("levels").scrollTop = 0;
  }

  function inspect(node) {
    const jump = $("locate-parent");
    $("details-name").textContent = label(node);
    $("metadata").replaceChildren();
    function field(name, value) {
      if (value) $("metadata").append(el("dt", "", name), el("dd", "", value));
    }
    const parent = nodes.get(node.parentId);
    jump.hidden = !parent;
    if (parent) {
      field(t("Delegated by", "由谁派发"), parent.titleForBoard);
      $("metadata").lastElementChild.append(" ", jump);
      jump.onclick = () => {
        $("details").close();
        locate(parent.id);
      };
    } else $("node-actions").prepend(jump);
    field(t("Level", "派发层级"), parent ? t("Level " + node.depth, "第 " + node.depth + " 层") : t("Main thread", "主线程"));
    field(t("Subagents", "下级代理"), t(node.children.length + " direct · " + node.size + " total",
      "直属 " + node.children.length + " 个 · 共 " + node.size + " 个"));
    field(t("Path", "路径"), node.path);
    field(t("Thread ID", "线程 ID"), node.id);
    if (node === root) {
      field(t("Title", "标题"), node.title);
      field(t("Project", "工作目录"), node.cwd);
    } else {
      field(t("Role", "角色"), node.role);
      field(t("Nickname", "昵称"), node.nickname);
      field(t("Model", "模型"), node.model);
      field(t("Spawn edge", "派发关系"), node.status && node.status + t(" (not live activity)", "（不代表实时运行状态）"));
    }
    field(t("Created", "创建时间"), time(node.createdAt, true));
    field(t("Updated", "更新时间"), time(node.updatedAt, true));
    if (!$("show-levels").disabled) {
      const own = node.posts || node.replies || authors.get(node.path) === node;
      field("Board", own ? t(node.posts + " posts · " + node.replies + " replies",
        node.posts + " 个主帖 · " + node.replies + " 条回复") : t("Author unknown", "无法唯一匹配作者"));
      const {channels = [], threads = []} = subscriptions?.get(node.id) || {};
      if (subscriptions) field(t("Subscriptions", "当前订阅"),
        t(channels.length + " channels · " + threads.length + " discussions",
          channels.length + " 个频道 · " + threads.length + " 个讨论"));
    }
    for (const mode of ["posts", "subscriptions", "inbox", "read", "timeline"]) {
      $("view-" + mode).disabled = mode !== "timeline" && $("show-levels").disabled;
      $("view-" + mode).onclick = () => {
        $("details").close();
        if (mode === "timeline") {
          showView("timeline");
          timeline.open(node.id);
        } else {
          showView("board");
          board.openAgent(node.id, mode);
        }
      };
    }
    $("copy-status").textContent = "";
    $("copy-id").onclick = async () => {
      try {
        await navigator.clipboard.writeText(node.id);
        $("copy-status").textContent = t("Copied", "已复制");
      } catch {
        $("copy-status").textContent = t("Select the ID above to copy it.", "请选中上方的 ID 复制。");
      }
    };
    $("details").showModal();
  }

  $("close-details").onclick = () => $("details").close();
  $("show-levels").onclick = () => setLevels($("levels").hidden);
  $("close-levels").onclick = () => {
    setLevels(false);
    $("show-levels").focus();
  };
  function setDirectory(open) {
    $("workspace").classList.toggle("hide-directory", !open);
    $("toggle-directory").setAttribute("aria-expanded", open);
  }
  $("toggle-directory").onclick = () => setDirectory($("toggle-directory").getAttribute("aria-expanded") !== "true");
  $("show-tree").onclick = () => showView("tree");
  $("show-board").onclick = () => {
    showView("board");
    board.resume();
  };
  $("show-timeline").onclick = () => {
    showView("timeline");
    timeline.resume();
  };
  $("back").onclick = () => {
    timeline.stop();
    $("workspace").classList.remove("viewing");
    $("threads").querySelector('[aria-current="true"]')?.focus();
  };
  $("threads").onclick = event => {
    const button = event.target.closest("button");
    if (!button) return;
    const item = snapshot.roots.find(r => r.id === button.dataset.id);
    if (item !== root) select(item);
    $("workspace").classList.add("viewing");
  };
  $("tree").onclick = event => {
    const button = event.target.closest("button");
    if (!button) return;
    const node = nodes.get(button.closest("li").dataset.id);
    if (button.matches(".toggle")) {
      const top = $("tree-scroll").scrollTop;
      if (!folded.delete(node.id)) folded.add(node.id);
      renderTree();
      $("tree-scroll").scrollTop = top;
      $("tree").querySelector('[data-id="' + CSS.escape(node.id) + '"] > .node .toggle')?.focus({ preventScroll: true });
    } else if (button.matches(".inspect")) {
      inspect(node);
    } else if (button.matches(".focus-branch")) {
      setFocus(node);
    } else if (button.matches(".related, .posts, .subscriptions")) {
      $("tree").querySelector(".located")?.classList.remove("located");
      located = node.id;
      button.closest("li").classList.add("located");
      showView("board");
      board.openAgent(node.id, button.className);
    }
  };
  $("thread-search").oninput = $("with-agents").onchange = () => {
    if (snapshot) directory();
  };
  function goTo(index) {
    page = index;
    renderTree();
    $("tree-scroll").scrollTop = 0;
  }
  $("prev").onclick = () => goTo(page - 1);
  $("next").onclick = () => goTo(page + 1);
  $("page").onchange = () => goTo(Number($("page").value));
  $("only-branches").onchange = () => goTo(0);
  $("agent-search").oninput = () => {
    located = null;
    if ($("agent-search").value.trim()) {
      beforeSearch ??= page;
      goTo(0);
    } else {
      goTo(beforeSearch ?? page);
      beforeSearch = null;
    }
  };
  $("expand-all").onclick = () => {
    folded.clear();
    renderTree();
  };
  $("collapse-all").onclick = () => {
    for (const node of nodes.values()) if (node.size && node !== focus) folded.add(node.id);
    goTo(page);
  };

  // Only the host can complete requests. Context changes never refresh a snapshot.
  let requestId = 0, connected = false, loading = false;
  const pending = new Map();
  const send = fields => host.postMessage({jsonrpc: "2.0", ...fields}, "*");
  function request(method, params) {
    const id = ++requestId;
    return new Promise((resolve, reject) => {
      const timeout = setTimeout(() => {
        pending.delete(id);
        reject(new Error(t("Codex did not respond.", "Codex 未响应。")));
      }, method === "tools/call" ? 90000 : 15000);
      pending.set(id, { resolve, reject, timeout });
      send({id, method, params});
    });
  }
  window.addEventListener("message", ({source, data}) => {
    if (source !== host || data?.jsonrpc !== "2.0") return;
    if (data.method === "ping" || data.method === "ui/resource-teardown") send({id: data.id, result: {}});
    else if (!data.method && pending.has(data.id)) {
      const { resolve, reject, timeout } = pending.get(data.id);
      clearTimeout(timeout);
      pending.delete(data.id);
      if (data.error) reject(new Error(data.error.message));
      else resolve(data.result);
    }
  });

  function localize() {
    document.documentElement.lang = lang;
    dateFormat = new Intl.DateTimeFormat(lang, { dateStyle: "short", timeStyle: "medium", hour12: false });
    for (const node of document.querySelectorAll("[data-zh]")) {
      if (node.tagName === "INPUT") {
        node.placeholder = t(node.placeholder, node.dataset.zh);
        node.setAttribute("aria-label", node.placeholder);
      } else node.textContent = t(node.textContent, node.dataset.zh);
    }
    $("next").setAttribute("aria-label", t("Next page", "下一页"));
    $("prev").setAttribute("aria-label", t("Previous page", "上一页"));
  }

  function decodeChunk(encoded) {
    if (Uint8Array.fromBase64) return Uint8Array.fromBase64(encoded);
    const raw = atob(encoded);
    const bytes = new Uint8Array(raw.length);
    for (let i = 0; i < raw.length; i++) bytes[i] = raw.charCodeAt(i);
    return bytes;
  }

  async function callTool(name, args) {
    const result = await request("tools/call", { name, arguments: args });
    if (result?.isError || !result?.structuredContent)
      throw new Error(result?.content?.[0]?.text || t("No data returned.", "未收到数据。"));
    return result.structuredContent;
  }

  async function transfer(tool, args) {
    const decoder = new TextDecoder("utf-8", { fatal: true });
    let text = "", continuation;
    do {
      const data = continuation ? await callTool("thread_tree_snapshot", { continuation }) : await callTool(tool, args);
      if (!data.chunk) return data;
      continuation = data.continuation;
      text += decoder.decode(decodeChunk(data.chunk), { stream: !!continuation });
    } while (continuation);
    return JSON.parse(text);
  }

  async function refresh() {
    if (loading) return;
    loading = $("refresh").disabled = true;
    $("error").hidden = true;
    $("snapshot-time").textContent = t("Loading…", "正在读取…");
    try {
      if (!connected) {
        const result = await request("ui/initialize", {
          appInfo: {name: "thread-tree", version: "1"},
          appCapabilities: {availableDisplayModes: ["inline", "fullscreen"]},
          protocolVersion: "2026-01-26",
        });
        lang = result.hostContext?.locale || lang;
        localize();
        send({method: "ui/notifications/initialized"});
        connected = true;
        const help = createFilterHelp(t);
        board = createBoard($("board-view"), t, locate, ids => loadActivity(ids, board), help, () => {
          showView("timeline");
          timeline.open(null);
        });
        timeline = createTimeline($("timeline-view"), t, locate, ids => loadActivity(ids, timeline), help,
          (postId, agentId) => {
            showView("board");
            board.openMessage(postId, agentId);
          },
          channel => board.channelMembers(channel, id => {
            showView("board");
            board.openAgent(id, "related");
          }));
        new ResizeObserver(() => {
          const main = document.querySelector("main");
          send({method: "ui/notifications/size-changed", params: {width: main.offsetWidth, height: main.offsetHeight}});
        }).observe(document.querySelector("main"));
      }
      timeline.stop();
      const next = await transfer("thread_tree_snapshot", {});
      if (!Array.isArray(next.roots) || !Array.isArray(next.agents) || !Array.isArray(next.board?.posts)
          || !Array.isArray(next.board?.channels)) throw new Error(t("Invalid snapshot.", "快照格式错误。"));
      next.children = new Map();
      for (const node of next.agents) {
        if (!next.children.has(node.parentId)) next.children.set(node.parentId, []);
        next.children.get(node.parentId).push(node);
      }
      for (const list of next.children.values()) list.sort((a, b) => b.createdAt - a.createdAt);
      // An inspection opened during the request still has actions bound to the old snapshot.
      $("details").close();
      snapshot = next;
      directory();
    } catch (error) {
      $("error").textContent = (snapshot ? t("Showing the previous snapshot. ", "已保留上次快照。") : "") + error.message;
      $("error").hidden = false;
    } finally {
      loading = $("refresh").disabled = false;
      $("snapshot-time").textContent = snapshot ? t("Snapshot · ", "快照 · ") + time(snapshot.capturedAt) : "";
      $("snapshot-time").title = snapshot ? time(snapshot.capturedAt, true) : "";
    }
  }

  $("refresh").onclick = refresh;
  if (host !== window) refresh();
  else $("empty").textContent = t("Open Thread Tree in Codex.", "请在 Codex 中打开 Thread Tree。");
})();
