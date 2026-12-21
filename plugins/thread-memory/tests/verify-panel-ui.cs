#:sdk Microsoft.NET.Sdk.Web
#:property PublishAot=false

using System.Diagnostics;
using System.Net.WebSockets;
using System.Runtime.CompilerServices;
using System.Text.Json;

if (args.Length > 2)
{
    Console.Error.WriteLine("Usage: dotnet run --file verify-panel-ui.cs -- [chromium.exe] [panel.html]");
    return 2;
}

try
{
    string browserPath = args.Length > 0 ? Path.GetFullPath(args[0]) : FindBrowser();
    string panelPath = args.Length > 1 ? Path.GetFullPath(args[1]) : DefaultPanelPath();
    string panel = await File.ReadAllTextAsync(panelPath);
    var builder = WebApplication.CreateSlimBuilder([]);
    builder.Logging.ClearProviders();
    await using var web = builder.Build();
    web.Urls.Add("http://127.0.0.1:0");
    web.MapGet("/", () => Results.Content(HostFixture.Html, "text/html; charset=utf-8"));
    web.MapGet("/panel", () => Results.Content(panel, "text/html; charset=utf-8"));
    await web.StartAsync();

    var profile = Directory.CreateTempSubdirectory("thread-memory-ui-");
    try
    {
        var launch = new ProcessStartInfo(browserPath) { UseShellExecute = false, CreateNoWindow = true };
        foreach (string flag in new[] { "--headless", "--disable-gpu", "--disable-extensions", "--disable-background-networking",
            "--no-first-run", "--no-default-browser-check", "--remote-debugging-port=0",
            "--user-data-dir=" + profile.FullName, "--window-size=1200,800", "about:blank" })
            launch.ArgumentList.Add(flag);

        using var browser = Process.Start(launch) ?? throw new InvalidOperationException("Could not start Chromium.");
        try
        {
            using var startup = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            string portFile = Path.Combine(profile.FullName, "DevToolsActivePort");
            string? port = null;
            while (port is null)
            {
                if (browser.HasExited) throw new InvalidOperationException("Chromium exited before opening DevTools.");
                if (File.Exists(portFile))
                    port = (await File.ReadAllLinesAsync(portFile, startup.Token)).FirstOrDefault();
                if (port is null) await Task.Delay(25, startup.Token);
            }
            using var http = new HttpClient(new HttpClientHandler { UseProxy = false });
            using var targets = JsonDocument.Parse(await http.GetStringAsync($"http://127.0.0.1:{port}/json/list", startup.Token));
            var target = targets.RootElement.EnumerateArray().Single(item => item.GetProperty("type").GetString() == "page");
            using var devTools = new DevTools();
            await devTools.Connect(new Uri(target.GetProperty("webSocketDebuggerUrl").GetString()!), startup.Token);
            await devTools.Command("Page.navigate", new { url = web.Urls.Single() });
            await VerifyUi(devTools);
            Console.WriteLine("Thread Memory browser checks passed.");
        }
        finally
        {
            if (!browser.HasExited)
            {
                browser.Kill(entireProcessTree: true);
                using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(10));
                await browser.WaitForExitAsync(shutdown.Token);
            }
        }
    }
    finally
    {
        for (int attempt = 0; ; attempt++)
        {
            try { profile.Delete(recursive: true); break; }
            catch (IOException) when (attempt < 20) { await Task.Delay(50); }
        }
    }
    return 0;
}
catch (Exception error)
{
    Console.Error.WriteLine(error.Message);
    return 1;
}

static async Task VerifyUi(DevTools browser)
{
    await browser.WaitFor("typeof el === 'function' && el('retry-connection')?.hidden === false && el('refresh').disabled",
        "A failed initialization should offer a connection retry.");
    await browser.Evaluate("el('retry-connection').click(); el('retry-connection').click()");
    await browser.WaitFor("el('retry-connection').hidden && el('refresh').getAttribute('aria-disabled') === 'false' && fixture.lists.length === 1",
        "A single retry should load the thread directory.");
    await browser.Check("fixture.initializations === 2", "Retry should issue one additional MCP initialization.");
    await VerifyFreshNoteStore(browser);
    await VerifyHook(browser);

    await browser.Evaluate("el('archive-status').value = 'active'; el('archive-status').dispatchEvent(new Event('change'))");
    await browser.WaitFor("fixture.lists.at(-1)?.archive_status === 'active' && el('threads').getAttribute('aria-busy') === 'false'",
        "The active-only thread filter should load.");
    await browser.Evaluate("el('threads').querySelector('button').click()");
    await browser.WaitFor("!el('reader-body').hidden && el('note').textContent.includes('Example saved note')",
        "The selected thread note should load.");
    await browser.Check("""
        (() => {
          const note = el('note');
          const task = note.querySelector('li input[type="checkbox"]');
          return mainNoteSelected() && noteDocumentContainsHeading() && !visible('note-description') &&
            note.querySelector('h4')?.textContent === 'Example saved note' &&
            task?.disabled && task.checked && note.textContent.includes('<strong>Literal HTML</strong>') &&
            !note.querySelector('strong');
        })()
        """, "The main note should show its ID and safely rendered Markdown together.");
    await browser.Check("""
        (() => {
          const quote = el('note').querySelector('blockquote > p');
          const [first, second] = quote.querySelectorAll('span');
          const step = second.getBoundingClientRect().top - first.getBoundingClientRect().top;
          const lineHeight = parseFloat(frame.contentWindow.getComputedStyle(quote).lineHeight);
          return Math.abs(step - lineHeight) < 1;
        })()
        """, "A rendered line break followed by a source newline should move down by one line.");
    await browser.Evaluate("""
        Object.defineProperty(frame.contentWindow.navigator, 'clipboard', {
          value: {writeText: async text => { fixture.copiedNote = text; }}
        });
        el('copy-summary').click();
        """);
    await browser.WaitFor("fixture.copiedNote === mainMarkdown", "Copy should preserve the original Markdown.");
    await VerifyNoteMetadata(browser);
    await VerifyTopicNotes(browser);
    await browser.Evaluate("fixture.rows[0].archived = true; el('refresh').click()");
    await browser.WaitFor("el('threads').querySelectorAll('button').length === 1 && el('reader-body').hidden",
        "Refresh should clear a selection that has just left the active filter.");
    await browser.Check("fixture.lists.at(-1).selected_thread_id === fixture.firstId",
        "Refresh should verify the selected thread even when it is no longer listed.");

    await VerifyNavigationLayout(browser);
    await VerifyOwnerNotes(browser);
    await VerifySelectionOnRefresh(browser);
    await VerifyInheritance(browser);
    await browser.Evaluate("controlPanelTimers()");
    await VerifyMarketplaceUpdate(browser);
    await VerifyCleanup(browser);
}

static async Task VerifyFreshNoteStore(DevTools browser)
{
    await browser.Check("fixture.storeMissing && !el('threads').querySelector('button') && !visible('status')",
        "An empty directory on first use should load without a storage warning.");
    await browser.Evaluate("el('search').value = freshId; el('search').dispatchEvent(new Event('input'))");
    await browser.WaitFor("el('threads').querySelector('button')?.dataset.thread === freshId",
        "A verified empty main thread should be discoverable by UUID before the note store exists.");
    await browser.Evaluate("el('threads').querySelector('button').click()");
    await browser.WaitFor("visible('note-directory') && emptyMainNote() && el('refresh').getAttribute('aria-disabled') === 'false'",
        "A verified empty main thread should be ready before the note store exists.");
    await browser.Evaluate("fixture.beforeEmptyRefresh = fixture.lists.length; el('refresh').click()");
    await browser.WaitFor("fixture.lists.length > fixture.beforeEmptyRefresh && el('refresh').getAttribute('aria-disabled') === 'false'",
        "Refreshing a verified empty main thread should complete while the store is absent.");
    await browser.Check("""
        fixture.storeMissing && fixture.lists.at(-1).selected_thread_id === freshId &&
        el('threads').querySelector('button')?.dataset.thread === freshId &&
        emptyMainNote() && noteChoices().length === 1 && !visible('topic-status') && !visible('note-metadata') &&
        !visible('status') && !visible('subagent-status')
        """, "Known empty directories and the selected main note should refresh without storage warnings.");
    await browser.Evaluate("fixture.storeMissing = false; el('search').value = ''; el('search').dispatchEvent(new Event('input'))");
    await browser.WaitFor("el('threads').querySelectorAll('button').length === 2 && el('refresh').getAttribute('aria-disabled') === 'false'",
        "Clearing the exact UUID search should restore the test directory.");
}

static async Task VerifyHook(DevTools browser)
{
    async Task Reply(string expected, string result)
    {
        await browser.WaitFor("fixture.hooks.length === 1", $"The panel should send one hook request for {expected}.");
        await browser.Check($"JSON.stringify(fixture.hooks[0].args) === JSON.stringify({expected})",
            $"Unexpected hook request, expected {expected}.");
        await browser.Evaluate($"fixture.hooks.shift().finish({result})");
        await browser.WaitFor("!el('check-hook').disabled", "The hook response should release the controls.");
    }

    const string check = "{action:'check'}";
    await browser.Check("""
        visible('show-hook') && !visible('hook-options') && el('check-hook').disabled &&
        el('threads').querySelectorAll('button').length === 2 && !visible('status')
        """, "The directory should remain usable while the single startup hook check is pending.");
    await Reply(check, "{status:'review', review_id:'current', message:'Review <b>this hook</b>.'}");
    await browser.Evaluate("el('show-hook').click()");
    await browser.Check("""
        el('show-hook').dataset.state === 'review' && visible('approve-hook') && !el('approve-hook').disabled &&
        el('approve-hook').textContent === 'Approve v1.2.3' && el('hook-heading').textContent.includes('Thread Memory v1.2.3') &&
        el('hook-heading').textContent.includes('PostToolUse') && el('hook-message').textContent.includes('<b>this hook</b>') &&
        !el('auto-hook').checked && el('hook-source').textContent.includes('github.com/jiangxiaoxu/jxx-codex-plugins')
        """, "The review should identify the current package and hook, render text literally and leave auto approval off.");
    await browser.Evaluate("el('approve-hook').click(); el('approve-hook').click(); el('check-hook').click()");
    await browser.Check("el('approve-hook').disabled && el('auto-hook').disabled && el('check-hook').disabled && el('update').disabled",
        "A pending approval must block competing hook changes.");
    await Reply("{action:'approve',review_id:'current'}", "{status:'approved',message:'Approval saved.'}");
    await browser.Check("!visible('approve-hook') && !el('auto-hook').checked && el('hook-message').textContent === 'Approval saved.'",
        "Manual approval must clear the review without enabling automatic approval.");
    await browser.Evaluate("el('auto-hook').click()");
    await Reply("{action:'set_auto',enabled:true}", "{status:'trusted',auto_enabled:true}");
    await browser.Check("el('auto-hook').checked && el('show-hook').dataset.state === 'trusted'", "The saved preference should be shown.");
    await browser.Evaluate("el('check-hook').click()");
    await Reply(check, "{status:'managed',auto_enabled:true}");
    await browser.Check("el('auto-hook').checked && !el('auto-hook').disabled && !visible('approve-hook')",
        "A policy change must still allow withdrawing a previous opt-in.");
    await browser.Evaluate("el('auto-hook').click()");
    await Reply("{action:'set_auto',enabled:false}", "{status:'managed'}");
    foreach (string state in new[] { "disabled", "managed", "unavailable" })
    {
        await browser.Evaluate("el('check-hook').click()");
        await Reply(check, $"{{status:'{state}',review_id:'stale'}}");
        await browser.Check("!visible('approve-hook') && el('auto-hook').disabled && !el('auto-hook').checked",
            $"A {state} hook must not allow approval.");
    }
    await browser.Evaluate("el('check-hook').click()");
    await Reply(check, "{status:'review'}");
    await browser.Check("!visible('approve-hook')", "A review without a review ID must not offer manual approval.");
    await browser.Evaluate("el('check-hook').click()");
    await browser.WaitFor("fixture.hooks.length === 1", "The panel should retry the check.");
    await browser.Evaluate("fixture.hooks.shift().fail('hook_error', 'Service offline.')");
    await browser.WaitFor("""
        el('hook-message').textContent === 'Service offline.' && el('auto-hook').disabled &&
        !el('check-hook').disabled && !visible('status') && !el('search').disabled
        """, "A hook service error should allow a retry and stay separate from the directory status.");
    await browser.Evaluate("el('show-hook').click()");
}

static async Task VerifyNoteMetadata(DevTools browser)
{
    await browser.Check("""
        (() => {
          const band = el('note-metadata');
          const owner = el('owner-notes');
          const reading = el('reader-body');
          return el('reader').contains(band) && !owner.contains(band) && !reading.contains(band) &&
            owner.getBoundingClientRect().bottom <= band.getBoundingClientRect().top &&
            band.getBoundingClientRect().bottom <= reading.getBoundingClientRect().top &&
            ['Last written', 'Last read', 'Size'].every(label => band.textContent.includes(label)) &&
            noteMetadataIs(fixture.mainWrittenAt, fixture.mainReadAt, mainMarkdown);
        })()
        """, "The main note's saved and read timestamps and UTF-8 size should appear above the reading area.");
    await browser.Check("""
        (() => {
          const reading = el('reader-body');
          const band = el('note-metadata');
          const top = band.getBoundingClientRect().top;
          reading.scrollTop = 90;
          fixture.metadataScroll = reading.scrollTop;
          return fixture.metadataScroll > 0 && band.getBoundingClientRect().top === top;
        })()
        """, "Scrolling the Markdown should leave the note metadata in place.");
    await browser.Evaluate("""
        fixture.mainWrittenAt = new Date(Date.now() - 45 * 60000).toISOString();
        fixture.mainReadAt = new Date(Date.now() - 5 * 60000).toISOString();
        fixture.metadataNote = el('note').firstElementChild;
        el('refresh').click();
        """);
    await browser.WaitFor("""
        noteMetadataIs(fixture.mainWrittenAt, fixture.mainReadAt, mainMarkdown) &&
        el('refresh').getAttribute('aria-disabled') === 'false'
        """, "An unchanged note body should still get updated metadata on refresh.");
    await browser.Check("el('reader-body').scrollTop === fixture.metadataScroll && el('note').firstElementChild === fixture.metadataNote",
        "A metadata-only refresh should preserve the Markdown and its scroll position.");
    await browser.Evaluate("fixture.noteStoreAvailable = false; el('refresh').click()");
    await browser.WaitFor("""
        el('detail-status').textContent.includes('Showing the last loaded note') &&
        el('refresh').getAttribute('aria-disabled') === 'false'
        """, "A failed refresh should report that the panel kept the saved note.");
    await browser.Check("""
        noteMetadataIs(fixture.mainWrittenAt, fixture.mainReadAt, mainMarkdown) &&
        el('reader-body').scrollTop === fixture.metadataScroll && el('note').firstElementChild === fixture.metadataNote
        """, "A failed refresh should keep the loaded metadata and the current reading position.");
    await browser.Evaluate("fixture.noteStoreAvailable = true; el('refresh').click()");
    await browser.WaitFor("!visible('status') && !visible('note-feedback') && el('refresh').getAttribute('aria-disabled') === 'false'",
        "A successful retry should clear the metadata refresh warning.");
}

static async Task VerifyTopicNotes(DevTools browser)
{
    await browser.WaitFor("topicRows().length === 2 && el('refresh').getAttribute('aria-disabled') === 'false'",
        "Selecting the thread should offer three note buttons.");
    await browser.Check("""
        rootPinned() && selected(el('root-thread')) && selected(el('main-note')) &&
        el('owner-notes').contains(el('note-choices')) && !el('owner-notes').querySelector('input') &&
        noteChoices().map(button => button.textContent).join(',') === ['Main note', runtimeId, 'output'].join(',') &&
        noteChoiceRows() === 1 && topicButton(runtimeId).title.includes('ComfyUI VRAM release')
        """, "A wide panel should fit the main note and both topic IDs in one compact row.");
    await browser.Evaluate("fixture.delayTopic = runtimeId; topicButton(runtimeId).focus()");
    await browser.Command("Input.dispatchKeyEvent", new { type = "keyDown", key = " ", code = "Space", windowsVirtualKeyCode = 32 });
    await browser.Command("Input.dispatchKeyEvent", new { type = "keyUp", key = " ", code = "Space", windowsVirtualKeyCode = 32 });
    await browser.WaitFor("fixture.topicReply", "The first topic read should be pending.");
    await browser.Check("!visible('note-metadata')", "A pending topic read should hide the previously selected main note's metadata.");
    await browser.Evaluate("topicButton('output').click()");
    await browser.WaitFor("""
        noteDocumentContainsHeading() && el('detail-heading').textContent === 'output' &&
        visible('note-description') && el('note-description').textContent === topicDescription &&
        el('note-description').children.length === 0 &&
        el('note').querySelector('h4')?.textContent === 'Output note text' &&
        el('note').querySelector('li')?.textContent === 'An indented item' &&
        el('note').textContent.includes('<strong>Literal topic HTML</strong>') && !el('note').querySelector('strong') &&
        !el('note').textContent.includes('description:')
        """, "The topic document should show its ID, literal description and rendered body together.");
    await browser.Check("""
        noteMetadataIs(fixture.noteUpdatedAt, null, topicResponse('output', fixture.topics.get(firstId).get('output')).markdown)
        """, "A topic with Unicode text should show the UTF-8 size of its full Markdown and an unavailable read time.");
    await browser.Evaluate("fixture.barrierReached = false; fixture.topicReply(); postBarrier()");
    await browser.WaitFor("fixture.barrierReached", "The iframe should process the held topic response.");
    await browser.Check("""
        el('detail-heading').textContent === 'output' && el('note').querySelector('h4')?.textContent === 'Output note text' &&
        selected(topicButton('output')) && selected(el('root-thread')) && !selected(el('main-note'))
        """, "A late read in the same thread should leave the current topic active.");
    await browser.Command("Emulation.setDeviceMetricsOverride", new { width = 410, height = 450, deviceScaleFactor = 1, mobile = false });
    await browser.WaitFor("visible('back-to-threads') && visible('note-directory') && visible('reader') && topicRows().length === 2",
        "A narrow panel should keep all three note choices with the reader.");
    await browser.Check("""
        noteChoiceRows() > 1 && noteChoices().every(button => button.getBoundingClientRect().right <=
          el('note-choices').getBoundingClientRect().right) &&
        el('note-metadata').scrollWidth <= el('note-metadata').clientWidth &&
        frame.contentDocument.documentElement.scrollWidth <= frame.contentWindow.innerWidth
        """, "The note buttons and metadata should fit without horizontal overflow on a narrow panel.");
    await browser.Command("Emulation.setDeviceMetricsOverride", new { width = 1200, height = 800, deviceScaleFactor = 1, mobile = false });
    await browser.Check("""
        Array.from(el('owner-notes').querySelectorAll('.owner-actions button'), button => button.id).join() ===
          'copy-summary,show-thread-id' && el('note-source').readOnly && !el('note').isContentEditable
        """, "The topic reader should offer copying and thread identity without editing controls.");
    await browser.Evaluate("""
        fixture.topics.get(firstId).set('output', {description:'Output naming', body:updatedTopicMarkdown});
        el('refresh').click();
        """);
    await browser.WaitFor("""
        el('detail-heading').textContent === 'output' && el('note-description').textContent === 'Output naming' &&
        el('note').querySelector('.note-plain-text')?.textContent === updatedTopicMarkdown &&
        !el('note').querySelector('strong') &&
        topicButton('output').getAttribute('aria-current') === 'true' &&
        topicButton('output').title.includes('Output naming') && el('refresh').getAttribute('aria-disabled') === 'false'
        """, "Refresh should keep the selected topic and safely display changes if rendered HTML is unavailable.");
    await browser.Evaluate("fixture.noteStoreAvailable = false; el('refresh').click()");
    await browser.WaitFor("visible('status') && el('refresh').getAttribute('aria-disabled') === 'false'", "Loss of a loaded note store should report a refresh warning.");
    await browser.Check("""
        topicRows().length === 2 && topicButton('output').getAttribute('aria-current') === 'true' &&
        el('note').textContent === updatedTopicMarkdown && el('detail-status').textContent.includes('Showing the last loaded note')
        """, "An unavailable store should preserve the selected topic and the loaded directory.");
    await browser.Evaluate("fixture.noteStoreAvailable = true; el('refresh').click()");
    await browser.WaitFor("!visible('status') && !visible('note-feedback') && el('refresh').getAttribute('aria-disabled') === 'false'",
        "Recovery should reload the selected topic and clear the warnings.");
    await browser.Evaluate("el('copy-summary').click()");
    await browser.WaitFor("fixture.copiedNote === topicResponse('output', fixture.topics.get(firstId).get('output')).markdown",
        "Copying a topic should include its stored description header.");
    await browser.Evaluate("el('main-note').click()");
    await browser.WaitFor("ownerIs('/root') && mainNoteSelected() && el('note').textContent.includes('Example saved note')",
        "The main note should remain accessible after browsing topics.");
    await browser.Evaluate("el('search').value = emptyId; el('search').dispatchEvent(new Event('input'))");
    await browser.WaitFor("el('threads').querySelector('button')?.dataset.thread === emptyId", "A full UUID should find a thread without any notes.");
    await browser.Evaluate("el('threads').querySelector('button').click()");
    await browser.WaitFor("""
        noteChoices().length === 1 && !visible('topic-status') && emptyMainNote() && !visible('note-metadata') &&
        el('refresh').getAttribute('aria-disabled') === 'false'
        """, "An empty thread should show an empty main note and topic directory.");
    await browser.Evaluate("""
        fixture.topics.set(emptyId, new Map([['setup', {description:'Local setup', body:''}]]));
        el('refresh').click();
        """);
    await browser.WaitFor("topicButton('setup') && el('refresh').getAttribute('aria-disabled') === 'false'",
        "Refresh should discover a topic created outside the panel.");
    await browser.Evaluate("topicButton('setup').focus(); topicButton('setup').click()");
    await browser.WaitFor("""
        el('detail-heading').textContent === 'setup' && el('note').textContent === '' &&
        visible('note-description') && el('note-description').textContent === 'Local setup' &&
        el('detail-status').textContent.includes('no Markdown body') &&
        noteMetadataIs(fixture.noteUpdatedAt, null, topicResponse('setup', fixture.topics.get(emptyId).get('setup')).markdown) &&
        selected(topicButton('setup')) && topicButton('setup').title.includes('Local setup') &&
        el('refresh').getAttribute('aria-disabled') === 'false'
        """, "A description-only topic should show the saved description, its size and an empty body.");
    await browser.Evaluate("fixture.topics.delete(emptyId); el('refresh').click()");
    await browser.WaitFor("""
        topicRows().length === 0 && ownerIs('/root') && mainNoteSelected() &&
        frame.contentDocument.activeElement === el('main-note') &&
        emptyMainNote() && !visible('note-metadata') && el('refresh').getAttribute('aria-disabled') === 'false'
        """, "Refresh should select and focus the main note when the focused topic was archived outside the panel.");
    await browser.Evaluate("el('search').value = ''; el('search').dispatchEvent(new Event('input'))");
    await browser.WaitFor("el('threads').querySelector('button')?.dataset.thread === firstId", "Clearing the UUID search should restore the directory.");
    await browser.Evaluate("el('threads').querySelector('button').click()");
    await browser.WaitFor("el('note').textContent.includes('Example saved note') && topicRows().length === 2",
        "The other thread should retain its main note and both topics.");
}

static async Task VerifyNavigationLayout(DevTools browser)
{
    await browser.Command("Emulation.setDeviceMetricsOverride", new { width = 320, height = 480, deviceScaleFactor = 1, mobile = false });
    await browser.WaitFor("""
        (() => {
          const doc = frame.contentDocument;
          const title = doc.querySelector('h1').getBoundingClientRect();
          const refresh = el('refresh').getBoundingClientRect();
          const manage = el('manage').getBoundingClientRect();
          const hook = el('show-hook').getBoundingClientRect();
          const update = el('update').getBoundingClientRect();
          return frame.contentWindow.innerWidth <= 320 && visible('refresh') && visible('manage') &&
            visible('update') && title.right <= update.left && update.right <= doc.documentElement.clientWidth &&
            title.top < update.bottom && update.top < title.bottom &&
            Math.abs(refresh.left - title.left) < 16 && title.bottom <= refresh.top &&
            refresh.right <= manage.left && manage.right <= hook.left && hook.top < manage.bottom &&
            hook.right <= doc.documentElement.clientWidth;
        })()
        """, "A narrow panel should keep Refresh and Manage data visible below the title, in that order.");
    await browser.Evaluate("el('show-hook').click()");
    await browser.Check("""
        (() => {
          const rect = el('hook-options').getBoundingClientRect();
          const button = el('show-hook').getBoundingClientRect();
          return visible('hook-options') && rect.left >= 0 && rect.right <= frame.contentDocument.documentElement.clientWidth &&
            rect.top >= button.bottom && rect.bottom <= frame.contentWindow.innerHeight &&
            el('hook-options').scrollWidth === el('hook-options').clientWidth;
        })()
        """, "The hook popover should fit inside a 320px panel without horizontal scrolling.");
    await browser.Evaluate("el('show-hook').click()");

    await browser.Command("Emulation.setDeviceMetricsOverride", new { width = 1440, height = 860, deviceScaleFactor = 1, mobile = false });
    await browser.Evaluate("el('threads').querySelector('button').click()");
    await browser.WaitFor("""
        visible('directory') && visible('note-directory') && visible('reader') &&
        ownerIs('/root') && mainNoteSelected() && !el('note-feedback').hidden &&
        emptyMainNote() && childNotePaths().length === 2
        """, "A wide panel should open the empty /root note beside its directory and the main threads.");
    await browser.Check("""
        (() => {
          const title = frame.contentDocument.querySelector('h1').getBoundingClientRect();
          const refresh = el('refresh').getBoundingClientRect();
          const manage = el('manage').getBoundingClientRect();
          return visible('refresh') && visible('manage') && title.right <= refresh.left &&
            refresh.left - title.right < refresh.width && refresh.right <= manage.left &&
            title.top < refresh.bottom && refresh.top < title.bottom;
        })()
        """, "A wide panel should keep its actions together beside its title.");
    await browser.Check("""
        ['directory', 'note-directory', 'reader'].every(id => effectiveBackground(el(id)) === 'rgb(24, 24, 24)') &&
        rootPinned() && childNotePaths().join() === [fixture.ownTitle, fixture.olderTitle].join()
        """, "The directories should share the reader's dark surface, with /root first and agent paths in update order.");
    await browser.Check("""
        (() => {
          const title = el('notes-heading');
          const style = frame.contentWindow.getComputedStyle(title);
          return title.textContent === fixture.rows[1].title && title.title === title.textContent &&
            title.scrollWidth > title.clientWidth && style.whiteSpace === 'nowrap' &&
            style.textOverflow === 'ellipsis' && style.overflowX === 'hidden';
        })()
        """, "A long thread title should take one line and keep its full text available.");
    await browser.Evaluate("el('subagent-threads').querySelector('button').click()");
    await browser.WaitFor("""
        visible('note-directory') && visible('reader') && rootPinned() &&
        ownerIs(fixture.ownTitle) && mainNoteSelected() && el('note').textContent.includes('Example saved note')
        """, "Opening a subagent note should retain the same directory.");
    await browser.Check("""
        (() => {
          const [heading, copy, id] = readerGeometry();
          return visible('copy-summary') && visible('show-thread-id') && copy.bottom <= heading.top &&
            Math.abs(copy.top - id.top) < 1 && noteDocumentContainsHeading();
        })()
        """, "The actions should share the owner header while the note itself shows just its ID.");
    await browser.Evaluate("fixture.readerGeometry = readerGeometry(); el('show-thread-id').click()");
    await browser.WaitFor("""
        el('thread-id').matches(':popover-open') && visible('detail-key') && el('detail-key').textContent === ownChild.thread_id
        """, "The Thread ID action should open the selected note's UUID.");
    await browser.Check("JSON.stringify(readerGeometry()) === JSON.stringify(fixture.readerGeometry)",
        "Opening Thread ID should leave the title, actions and note body in place.");
    await browser.Evaluate("el('subagent-search').value = 'no match'; el('subagent-search').dispatchEvent(new Event('input'))");
    await browser.WaitFor("fixture.childQuery === 'no match' && childNotePaths().length === 0 && rootPinned()",
        "A search that excludes every subagent should keep /root available.");
    await browser.Evaluate("el('root-thread').click()");
    await browser.WaitFor("""
        ownerIs('/root') && emptyMainNote() &&
        !visible('copy-summary') && !el('thread-id').matches(':popover-open')
        """, "Clicking an empty /root should hide the copy action and close the previous thread's ID.");
    await browser.Evaluate("el('subagent-search').value = ''; el('subagent-search').dispatchEvent(new Event('input'))");
    await browser.WaitFor("childNotePaths().length === 2", "Clearing the search should restore the subagent notes.");

    await browser.Evaluate("""
        fixture.extraChildren = 48;
        send({method:'ui/notifications/host-context-changed', params:{displayMode:'fullscreen'}});
        el('refresh').click();
        """);
    await browser.WaitFor("frame.contentDocument.documentElement.dataset.display === 'fullscreen' && el('subagent-page').textContent === 'Page 1 of 2'",
        "The full note directory should open in fullscreen.");
    await browser.Check("""
        (() => {
          const notes = el('subagent-threads');
          notes.scrollTop = 120;
          const before = notes.scrollTop;
          el('threads').querySelector('button').click();
          return before > 0 && notes.scrollTop === before;
        })()
        """, "Clicking the already selected main thread should keep the note directory's scroll position.");
    await browser.Evaluate("el('subagent-threads').scrollTop = 0");
    await browser.Command("Emulation.setDeviceMetricsOverride", new { width = 480, height = 320, deviceScaleFactor = 1, mobile = false });
    await browser.WaitFor("visible('back-to-threads') && !visible('directory') && visible('note-directory') && visible('reader')",
        "A narrow panel should keep the note directory and the reader together, with a way back to main threads.");
    await browser.Evaluate("el('subagent-threads').querySelector('button').click()");
    await browser.WaitFor("""
        visible('note-directory') && visible('reader') && rootPinned() &&
        ownerIs(fixture.ownTitle) && mainNoteSelected() && el('note').textContent.includes('Example saved note')
        """,
        "Opening an agent note on a narrow panel should leave the common directory and /root available.");
    await browser.Check("el('note').getBoundingClientRect().bottom <= el('reader-body').getBoundingClientRect().bottom",
        "The saved note should fit in its reader even in a short fullscreen panel with a full directory.");
    await browser.Evaluate("el('back-to-threads').click()");
    await browser.WaitFor("visible('directory') && !visible('note-directory') && !visible('reader')",
        "Narrow navigation should return to the main thread directory.");
    await browser.Command("Emulation.setDeviceMetricsOverride", new { width = 1440, height = 860, deviceScaleFactor = 1, mobile = false });
    await browser.WaitFor("visible('directory') && visible('note-directory') && visible('reader')",
        "The wide layout should restore the directories and reader.");
    await browser.Evaluate("""
        fixture.extraChildren = 0;
        send({method:'ui/notifications/host-context-changed', params:{displayMode:'inline'}});
        el('refresh').click();
        """);
    await browser.WaitFor("childNotePaths().length === 2 && el('refresh').getAttribute('aria-disabled') === 'false'",
        "Leaving fullscreen should restore the ordinary note directory.");
}

static async Task VerifyOwnerNotes(DevTools browser)
{
    await browser.Evaluate("el('root-thread').click()");
    await browser.WaitFor("""
        ownerIs('/root') && mainNoteSelected() && topicButton('output')?.title.includes('Root output settings') &&
        noteChoices().length === 2 && noteChoiceRows() === 1
        """,
        "The root thread should start on its own main note and list its own output topic.");
    await browser.Evaluate("topicButton('output').click()");
    await browser.WaitFor("el('note').textContent === 'Root output note'", "The root output topic should render its own text.");
    await browser.Evaluate("fixture.delayTopic = 'output'; el('refresh').click()");
    await browser.WaitFor("fixture.delayTopic === undefined && fixture.topicReply", "The root output refresh should be pending.");
    await browser.Evaluate("childButton(ownChild.thread_id).click()");
    await browser.WaitFor("""
        ownerIs(fixture.ownTitle) && mainNoteSelected() && selected(childButton(ownChild.thread_id)) &&
        !selected(el('root-thread')) && el('note').textContent.includes('Example saved note') &&
        topicButton('output')?.title.includes('Child output settings')
        """, "The child thread should start on its own main note with its own topic directory.");
    await browser.Evaluate("topicButton('output').click()");
    await browser.WaitFor("el('note').textContent === 'Child output note'", "Opening the shared topic ID should read from the selected child.");
    await browser.Evaluate("fixture.barrierReached = false; fixture.topicReply(); postBarrier()");
    await browser.WaitFor("fixture.barrierReached && el('refresh').getAttribute('aria-disabled') === 'false'",
        "The iframe should process the held root output response.");
    await browser.Check("""
        ownerIs(fixture.ownTitle) && selected(childButton(ownChild.thread_id)) && selected(topicButton('output')) &&
        el('detail-heading').textContent === 'output' && el('note').textContent === 'Child output note'
        """, "A stale response for the same note ID in another thread should leave the child topic selected.");

    await browser.Evaluate("fixture.delayTopics = ownChild.thread_id; el('refresh').click()");
    await browser.WaitFor("fixture.topicListReply", "The child topic directory refresh should be pending.");
    await browser.Evaluate("el('root-thread').click()");
    await browser.WaitFor("ownerIs('/root') && mainNoteSelected() && topicButton('output')?.title.includes('Root output settings')",
        "Reopening the root thread should return to its main note and directory.");
    await browser.Evaluate("fixture.barrierReached = false; fixture.topicListReply(); postBarrier()");
    await browser.WaitFor("fixture.barrierReached && el('refresh').getAttribute('aria-disabled') === 'false'",
        "The iframe should process the held child directory response.");
    await browser.Check("""
        ownerIs('/root') && mainNoteSelected() && topicRows().length === 1 &&
        topicButton('output')?.title.includes('Root output settings')
        """, "A late topic listing from a different owner should leave the root directory unchanged.");

    await browser.Evaluate("fixture.ownChildAvailability = false; el('refresh').click()");
    await browser.WaitFor("childButton(ownChild.thread_id) && el('refresh').getAttribute('aria-disabled') === 'false'",
        "A child with topics should stay in the directory when it has no main note.");
    await browser.Evaluate("childButton(ownChild.thread_id).click()");
    await browser.WaitFor("""
        ownerIs(fixture.ownTitle) && emptyMainNote() &&
        topicButton('output')?.title.includes('Child output settings')
        """, "A topic-only child should show its own empty main note and let the user choose a topic.");
    await browser.Evaluate("topicButton('output').click()");
    await browser.WaitFor("selected(topicButton('output')) && el('note').textContent === 'Child output note'",
        "The topic-only child should still open its saved topics.");
    await browser.Evaluate("fixture.topics.get(ownChild.thread_id).delete('output'); el('refresh').click()");
    await browser.WaitFor("""
        ownerIs(fixture.ownTitle) && emptyMainNote() && selected(childButton(ownChild.thread_id)) &&
        topicButton('setup') && !topicButton('output') &&
        el('refresh').getAttribute('aria-disabled') === 'false'
        """, "Archiving a child topic should return to its own main note while other topics remain available.");
    await browser.Evaluate("fixture.ownChildAvailability = true; fixture.topics.delete(ownChild.thread_id); el('refresh').click()");
    await browser.WaitFor("el('note').textContent.includes('Example saved note') && el('refresh').getAttribute('aria-disabled') === 'false'",
        "Restoring the child main note should keep the child selected for the refresh tests.");
}

static async Task VerifySelectionOnRefresh(DevTools browser)
{
    await browser.Evaluate("el('subagent-threads').querySelector('button').click()");
    await browser.WaitFor("ownerIs(fixture.ownTitle) && mainNoteSelected() && el('note').textContent.includes('Example saved note')",
        "The selected child note should be ready for the refresh test.");
    await browser.Evaluate("fixture.ownChildAvailability = null; el('refresh').click()");
    await browser.WaitFor("fixture.lastReadArgs?.thread_id === ownChild.thread_id && el('refresh').getAttribute('aria-disabled') === 'false'",
        "The selected child should be rechecked during refresh.");
    await browser.Check("""
        ownerIs(fixture.ownTitle) && mainNoteSelected() && el('note').textContent.includes('Example saved note') &&
        el('detail-status').textContent.includes('Showing the last loaded note')
        """, "An inconclusive note read should keep the selected child and its last loaded text.");
    await browser.Evaluate("fixture.ownChildAvailability = false; el('refresh').click()");
    await browser.WaitFor("""
        ownerIs('/root') && emptyMainNote() &&
        !childNotePaths().includes(fixture.ownTitle) && el('refresh').getAttribute('aria-disabled') === 'false'
        """, "A successful read of a vanished child note should fall back to /root.");

    await browser.Evaluate("fixture.ownChildAvailability = true; fixture.hiddenMainAvailability = null; el('refresh').click()");
    await browser.WaitFor("el('threads').querySelectorAll('button').length === 0 && el('refresh').getAttribute('aria-disabled') === 'false'",
        "The selected main thread should be absent from the visible list during an inconclusive refresh.");
    await browser.Check("""
        visible('note-directory') && visible('reader-body') && ownerIs('/root') && mainNoteSelected() &&
        fixture.lists.at(-1).selected_thread_id === fixture.secondId
        """, "A refresh without definitive main thread availability should keep the selected thread.");

    await browser.Evaluate("fixture.hiddenMainAvailability = false; el('refresh').click()");
    await browser.WaitFor("!visible('note-directory') && !visible('reader-body') && el('refresh').getAttribute('aria-disabled') === 'false'",
        "Only a definitive missing result should clear a disappeared main thread.");
    await browser.Evaluate("fixture.hiddenMainAvailability = undefined; el('refresh').click()");
    await browser.WaitFor("el('threads').querySelectorAll('button').length === 1 && el('refresh').getAttribute('aria-disabled') === 'false'",
        "Restored thread results should be visible again.");
}

static async Task VerifyInheritance(DevTools browser)
{
    await browser.Evaluate("el('threads').querySelector('button').click()");
    await browser.WaitFor("!el('include-inherited-control').hidden && childNotePaths().length === 2",
        "A fork should offer inherited notes while showing its own notes by default.");
    await browser.Evaluate("el('include-inherited').click()");
    await browser.WaitFor("childNotePaths().length === 3",
        "Checking the inheritance filter should list the saved snapshot.");
    await browser.Evaluate("el('subagent-threads').querySelector('button').click()");
    await browser.WaitFor("ownerIs(fixture.ownTitle) && !visible('owner-inherited') && el('note').textContent === 'Example saved note'",
        "The current child note should have its own unmarked scope.");
    await browser.Evaluate("childButton(inheritedId).click()");
    await browser.WaitFor("""
        ownerIs(inheritedChild.title) && mainNoteSelected() && visible('owner-inherited') &&
        el('owner-notes').contains(el('owner-inherited')) && visible('owner-fork') &&
        noteDocumentContainsHeading() && el('note').textContent === 'Example fork snapshot' &&
        noteMetadataIs(fixture.noteUpdatedAt, null, 'Example fork snapshot') &&
        topicButton('output')?.title.includes('Historical output settings')
        """,
        "An inherited snapshot should display its saved note and mark the note owner's scope.");
    await browser.Check("fixture.lastTopicList?.thread_id === inheritedId && fixture.lastTopicList.from_fork === secondId",
        "The inherited topic listing should be scoped to the selected fork.");
    await browser.Evaluate("topicButton('output').click()");
    await browser.WaitFor("""
        ownerIs(inheritedChild.title) && selected(childButton(inheritedId)) && selected(topicButton('output')) &&
        visible('owner-inherited') && el('note').textContent === 'Historical output note'
        """, "An inherited topic should use its historical body and keep the inherited thread selected.");
    await browser.Check("fixture.lastReadArgs?.thread_id === inheritedId && fixture.lastReadArgs.from_fork === secondId && fixture.lastReadArgs.note_id === 'output'",
        "The inherited topic read should be scoped to the selected fork.");
    await browser.Evaluate("el('main-note').click()");
    await browser.WaitFor("mainNoteSelected() && el('note').textContent.includes('Example fork snapshot') && el('refresh').getAttribute('aria-disabled') === 'false'",
        "The inherited thread's main note should stay available after reading a topic.");

    await browser.Evaluate("fixture.inheritance = 'unavailable'; el('refresh').click()");
    await browser.WaitFor("""
        !el('subagent-status').hidden && el('subagent-status').textContent.includes('Could not verify the fork history') &&
        el('detail-status').textContent.includes('Showing the last loaded note')
        """, "A transient fork read failure should warn about both the directory and snapshot.");
    await browser.Check("""
        !el('include-inherited-control').hidden && el('include-inherited').checked &&
        childNotePaths().length === 3 &&
        !el('owner-inherited').hidden && el('note').textContent.includes('Example fork snapshot')
        """, "An unavailable fork should retain its filter, previously loaded directory and selected note.");

    await browser.WaitFor("el('refresh').getAttribute('aria-disabled') === 'false'", "The fork refresh should settle.");
    await browser.Evaluate("fixture.inheritance = 'partial'; el('refresh').click()");
    await browser.WaitFor("""
        el('subagent-status').textContent.includes('Some inherited notes') &&
        childNotePaths().length === 2 &&
        el('refresh').getAttribute('aria-disabled') === 'false'
        """, "A partial result should show verified notes with a warning.");
    await browser.Check("el('include-inherited').checked && el('note').textContent.includes('Example fork snapshot')",
        "A partial result should keep the filter and the selected snapshot.");

    await browser.Evaluate("fixture.inheritance = 'available'; el('refresh').click()");
    await browser.WaitFor("""
        el('subagent-status').hidden && el('note-feedback').hidden && el('include-inherited').checked &&
        childNotePaths().length === 3 &&
        el('refresh').getAttribute('aria-disabled') === 'false'
        """, "A successful retry should restore the complete directory and clear the temporary warnings.");

    await browser.Evaluate("fixture.extraChildren = 48; el('refresh').click()");
    await browser.WaitFor("el('subagent-page').textContent === 'Page 1 of 3' && el('refresh').getAttribute('aria-disabled') === 'false'",
        "The complete inherited directory should have three pages.");
    await browser.Evaluate("el('subagent-next').click()");
    await browser.WaitFor("el('subagent-page').textContent === 'Page 2 of 3' && el('subagent-next').getAttribute('aria-disabled') === 'false'",
        "The second subagent page should load.");
    await browser.Evaluate("el('subagent-next').click()");
    await browser.WaitFor("""
        el('subagent-page').textContent === 'Page 3 of 3' &&
        el('subagent-threads').querySelector('button')?.dataset.thread === fixture.inheritedId &&
        el('refresh').getAttribute('aria-disabled') === 'false' && rootPinned()
        """, "The third subagent page should show the inherited snapshot below /root.");
    await browser.Evaluate("fixture.inheritance = 'partial'; el('refresh').click()");
    await browser.WaitFor("""
        !el('subagent-status').hidden && el('subagent-status').textContent.includes('Some inherited notes') &&
        el('refresh').getAttribute('aria-disabled') === 'false'
        """, "The partial refresh should warn that the inheritance view is incomplete.");
    await browser.Check("""
        el('subagent-page').textContent === 'Page 3 of 3' &&
        el('subagent-threads').querySelector('button')?.dataset.thread === fixture.inheritedId
        """, "A temporarily clamped result should keep the cached third page.");
    await browser.Evaluate("fixture.inheritance = 'available'; el('refresh').click()");
    await browser.WaitFor("""
        fixture.requestedChildPage === 3 && el('subagent-status').hidden &&
        el('subagent-page').textContent === 'Page 3 of 3'
        """, "Recovery should request the preserved page and clear the warning.");

    await browser.Evaluate("fixture.noteStoreAvailable = false; el('refresh').click()");
    await browser.WaitFor("""
        visible('status') && visible('subagent-status') && visible('note-feedback') &&
        el('refresh').getAttribute('aria-disabled') === 'false'
        """, "The thread and note directories should report temporarily unavailable storage.");
    await browser.Check("""
        el('threads').querySelector('button')?.dataset.thread === fixture.secondId && el('archive-status').value === 'active' &&
        el('subagent-page').textContent === 'Page 3 of 3' && el('include-inherited').checked &&
        el('subagent-threads').querySelector('button')?.dataset.thread === fixture.inheritedId &&
        el('note').textContent.includes('Example fork snapshot')
        """, "An unavailable note store should retain the loaded directories, filters, child page and note text.");
    await browser.Evaluate("fixture.noteStoreAvailable = true; el('refresh').click()");
    await browser.WaitFor("""
        !visible('status') && !visible('subagent-status') && !visible('note-feedback') &&
        el('refresh').getAttribute('aria-disabled') === 'false' && fixture.requestedChildPage === 3 &&
        el('threads').querySelector('button')?.dataset.thread === fixture.secondId &&
        el('subagent-threads').querySelector('button')?.dataset.thread === fixture.inheritedId
        """, "A successful refresh should reload the retained page and clear the storage warnings.");
}

static async Task VerifyMarketplaceUpdate(DevTools browser)
{
    await browser.Check("""
        el('update').title.includes('jxx-codex-plugins') && el('update').title.includes('all configured plugins') &&
        !fixture.updates.length
        """, "Update should disclose its scope and require an explicit click.");
    await browser.Evaluate("fixture.version = el('plugin-version').textContent; el('update').click(); el('update').click()");
    await browser.WaitFor("fixture.updates.length === 1 && JSON.stringify(fixture.updates[0].args) === '{}'",
        "One click should send a single update request without an arbitrary marketplace name.");
    await browser.Evaluate("advancePanelTimers(89000)");
    await browser.Check("""
        visible('update-status') && el('update').disabled && el('check-hook').disabled && el('approve-hook').disabled &&
        !el('search').disabled && !el('refresh').disabled
        """, "A long marketplace request should keep the directory usable and prevent duplicate updates.");
    await browser.Evaluate("fixture.updates[0].finish({status:'updated',message:'Reopen <panel>.'})");
    await browser.WaitFor("!el('update').disabled && el('update-status').textContent === 'Reopen <panel>.'",
        "The update result should be displayed as plain text.");
    await browser.Check("!fixture.hooks.length && el('plugin-version').textContent === fixture.version",
        "An update must not trigger approval or change the current panel's version badge.");
    await browser.Evaluate("el('update').click()");
    await browser.WaitFor("fixture.updates.length === 2", "The marketplace should allow another update.");
    await browser.Evaluate("advancePanelTimers(90000)");
    await browser.WaitFor("!el('update').disabled && el('update-status').textContent.includes('unknown')",
        "An update timeout should report an unknown result at 90 seconds.");
}

static async Task VerifyCleanup(DevTools browser)
{
    await browser.Evaluate("el('manage').click(); el('check-cleanup').click()");
    await browser.WaitFor("fixture.previews.length === 1", "The first cleanup preview should reach the host.");
    await browser.Evaluate("advancePanelTimers(24000); el('close-manager').click(); el('manage').click(); el('check-cleanup').click()");
    await browser.WaitFor("fixture.previews.length === 2", "Reopening Manage should allow a new cleanup preview.");
    await browser.Evaluate("advancePanelTimers(1000); fixture.previews[0]({status:'ok', thread_ids:[fixture.firstId]}); postBarrier()");
    await browser.WaitFor("fixture.barrierReached", "The iframe should process the stale cleanup response.");
    await browser.Check("""
        el('management-dialog').open && !el('cleanup-dialog').open &&
        !el('cleanup-status').textContent.startsWith('Still checking') && el('check-cleanup').disabled
        """, "A closed preview must not open a confirmation or change the new preview's progress.");
    await browser.Evaluate("advancePanelTimers(24000)");
    await browser.WaitFor("el('cleanup-status').textContent.startsWith('Still checking') && el('check-cleanup').disabled",
        "A cleanup preview still running after the usual deadline should show progress and stay pending.");
    await browser.Evaluate("fixture.previews[1]({status:'ok', thread_ids:fixture.cleanupCandidates})");
    await browser.WaitFor("""el('cleanup-dialog').open && el('missing-threads').textContent === fixture.cleanupCandidates.join('\n')""",
        "A slow current preview should still offer its candidates for confirmation.");

    await browser.Evaluate("el('delete-cleanup').click()");
    await browser.WaitFor("fixture.deletion", "The confirmed deletion should reach the host.");
    await browser.Check("fixture.deletion.ids.join() === fixture.cleanupCandidates.join()",
        "The confirmed deletion should use only the current preview's candidates.");
    await browser.Evaluate("advancePanelTimers(25000)");
    await browser.WaitFor("el('cleanup-status').textContent.startsWith('Still deleting') && el('check-cleanup').disabled",
        "A deletion still running after the usual deadline should show progress and stay pending.");
    await browser.Evaluate("el('close-manager').click()");
    await browser.Check("!el('cleanup-page-status').hidden && el('cleanup-page-status').textContent.startsWith('Still deleting')",
        "Cleanup should remain visible after closing Manage.");
    await browser.Evaluate("""
        fixture.rows.splice(1, 1);
        fixture.deletion.finish({status:'ok', thread_ids:[fixture.secondId], deleted:1,
          kept_thread_ids:[fixture.cleanupCandidates[1]], skipped_thread_count:1, reason:'A surviving attachment references this thread.'});
        """);
    await browser.WaitFor("""
        el('cleanup-page-status').textContent.includes('Cleanup completed (1 change).') &&
        el('cleanup-page-status').textContent.includes('Kept data for 1 thread that is still present.') &&
        el('cleanup-page-status').textContent.includes('A surviving attachment references this thread.') &&
        !el('threads').querySelector('button') && !el('check-cleanup').disabled
        """, "A late cleanup result should show the partial-success warning and refresh the directory.");
}

static string FindBrowser()
{
    foreach (var (folder, relativePath) in new[]
    {
        (Environment.SpecialFolder.ProgramFiles, @"Google\Chrome\Application\chrome.exe"),
        (Environment.SpecialFolder.ProgramFilesX86, @"Google\Chrome\Application\chrome.exe"),
        (Environment.SpecialFolder.LocalApplicationData, @"Google\Chrome\Application\chrome.exe"),
        (Environment.SpecialFolder.ProgramFilesX86, @"Microsoft\Edge\Application\msedge.exe"),
        (Environment.SpecialFolder.ProgramFiles, @"Microsoft\Edge\Application\msedge.exe"),
    })
    {
        string path = Path.Combine(Environment.GetFolderPath(folder), relativePath);
        if (File.Exists(path)) return path;
    }
    throw new FileNotFoundException("Chrome or Edge was not found. Pass its executable path after --.");
}

static string DefaultPanelPath([CallerFilePath] string path = "") =>
    Path.Combine(Directory.GetParent(Path.GetDirectoryName(path)!)!.FullName,
        "panel", "assets", "handoffs.html");

sealed class DevTools : IDisposable
{
    private readonly ClientWebSocket socket = new();
    private int id;

    public Task Connect(Uri url, CancellationToken token) => socket.ConnectAsync(url, token);

    public async Task<JsonElement> Command(string method, object parameters)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        int requestId = ++id;
        await socket.SendAsync(JsonSerializer.SerializeToUtf8Bytes(new { id = requestId, method, @params = parameters }),
            WebSocketMessageType.Text, true, deadline.Token);
        byte[] buffer = new byte[8192];
        while (true)
        {
            using var data = new MemoryStream();
            ValueWebSocketReceiveResult received;
            do
            {
                received = await socket.ReceiveAsync(buffer.AsMemory(), deadline.Token);
                if (received.MessageType == WebSocketMessageType.Close) throw new IOException("Chromium closed DevTools.");
                data.Write(buffer, 0, received.Count);
            } while (!received.EndOfMessage);
            data.Position = 0;
            using var parsed = await JsonDocument.ParseAsync(data, cancellationToken: deadline.Token);
            var message = parsed.RootElement;
            if (!message.TryGetProperty("id", out var reply) || reply.GetInt32() != requestId) continue;
            if (message.TryGetProperty("error", out var error)) throw new InvalidOperationException(error.ToString());
            return message.GetProperty("result").Clone();
        }
    }

    public async Task<JsonElement> Evaluate(string expression)
    {
        var evaluation = await Command("Runtime.evaluate", new { expression, returnByValue = true });
        if (evaluation.TryGetProperty("exceptionDetails", out var error))
            throw new InvalidOperationException(error.GetProperty("exception").GetProperty("description").GetString());
        return evaluation.GetProperty("result").TryGetProperty("value", out var value) ? value : default;
    }

    public async Task WaitFor(string expression, string failure)
    {
        var elapsed = Stopwatch.StartNew();
        do
        {
            if ((await Evaluate($"Boolean({expression})")).GetBoolean()) return;
            await Task.Delay(25);
        } while (elapsed.Elapsed < TimeSpan.FromSeconds(5));
        throw new InvalidOperationException(failure);
    }

    public async Task Check(string expression, string failure)
    {
        if (!(await Evaluate($"Boolean({expression})")).GetBoolean()) throw new InvalidOperationException(failure);
    }

    public void Dispose() => socket.Dispose();
}

static class HostFixture
{
    public const string Html = """
        <!doctype html>
        <meta charset="utf-8">
        <title>Thread Memory UI test</title>
        <style>body{margin:0}iframe{display:block;width:100vw;height:100vh;border:0}</style>
        <body>
        <script>
        const frame = document.createElement('iframe');
        const el = id => frame.contentDocument?.getElementById(id);
        const visible = id => {
          const node = el(id);
          return node?.getClientRects().length > 0 && frame.contentWindow.getComputedStyle(node).visibility === 'visible';
        };
        const readerGeometry = () => ['detail-heading', 'copy-summary', 'show-thread-id', 'reader-body']
          .map(id => el(id).getBoundingClientRect().toJSON());
        const childNotePaths = () => Array.from(el('subagent-threads').querySelectorAll('button .label'), label => label.textContent);
        const childButton = id => Array.from(el('subagent-threads').querySelectorAll('button')).find(button => button.dataset.thread === id);
        const noteChoices = () => Array.from(el('note-choices').querySelectorAll('button'));
        const noteChoiceRows = () => new Set(noteChoices().map(button => button.offsetTop)).size;
        const topicRows = () => noteChoices().filter(button => button.hasAttribute('data-note'));
        const topicButton = id => topicRows().find(button => button.dataset.note === id);
        const selected = button => button?.getAttribute('aria-current') === 'true';
        const ownerIs = title => el('owner-heading').textContent === title;
        const mainNoteSelected = () => selected(el('main-note')) && el('detail-heading').textContent === 'main';
        const noteDocumentContainsHeading = () => {
          const document = el('note').closest('article');
          return el('reader-body').contains(document) && document.contains(el('detail-heading')) &&
            document.contains(el('note-description'));
        };
        const emptyMainNote = () => mainNoteSelected() && el('detail-status').textContent.includes('no saved main note');
        function noteMetadataIs(writtenAt, readAt, markdown) {
          const timestampIs = (id, when) => {
            const value = el(id);
            return visible(id) && (when ? value.querySelector('time')?.dateTime === when && value.textContent.trim() !== '—'
              : value.textContent.trim() === '—' && !value.querySelector('time'));
          };
          const bytes = new TextEncoder().encode(markdown).length;
          const number = new frame.contentWindow.Intl.NumberFormat(undefined, {maximumFractionDigits:1});
          const size = el('note-size');
          const expected = bytes < 1024 ? number.format(bytes) + ' B' : number.format(bytes / 1024) + ' KiB';
          return visible('note-metadata') && timestampIs('note-written-at', writtenAt) && timestampIs('note-read-at', readAt) &&
            visible('note-size') && size.textContent === expected && size.title.includes(number.format(bytes) + ' UTF-8 bytes');
        }
        const rootPinned = () => {
          const firstChild = el('subagent-threads').querySelector('button');
          return visible('root-thread') && el('root-thread').querySelector('.label')?.textContent === '/root' &&
            (!firstChild || el('root-thread').getBoundingClientRect().bottom <= firstChild.getBoundingClientRect().top);
        };
        function effectiveBackground(node) {
          while (node) {
            const color = frame.contentWindow.getComputedStyle(node).backgroundColor;
            if (color !== 'rgba(0, 0, 0, 0)') return color;
            node = node.parentElement;
          }
        }
        const firstId = '00000000-0000-4000-8000-000000000001';
        const secondId = '00000000-0000-4000-8000-000000000002';
        const emptyId = '00000000-0000-4000-8000-000000000008';
        const freshId = '00000000-0000-4000-8000-000000000009';
        const emptyThread = {thread_id:emptyId, title:'Verified empty thread', archived:false, latest_at:null};
        const freshThread = {...emptyThread, thread_id:freshId};
        const rows = [firstId, secondId].map((thread_id, i) => ({
          thread_id, title: i === 0 ? 'Thread 1' : 'Thread 2 with a long title '.repeat(8).trim(),
          archived:false, latest_at:'2026-11-24T08:29:00Z'
        }));
        const inheritedId = '00000000-0000-4000-8000-000000000003';
        const ownTitle = '/root/principal_language';
        const olderTitle = '/root/archived_worker';
        const ownChild = {...rows[1], thread_id:'00000000-0000-4000-8000-000000000004', title:ownTitle};
        const olderChild = {...ownChild, thread_id:'00000000-0000-4000-8000-000000000007',
          latest_at:'2026-11-23T08:29:00Z', title:olderTitle};
        const inheritedChild = {...rows[1], thread_id:inheritedId, latest_at:'2026-11-21T08:29:00Z',
          title:'/root/inherited_context', inherited:true};
        const mainEntries = Array.from({length:24}, (_, index) => 'Saved entry ' + (index + 1));
        const mainMarkdown = '## Example saved note\n\n> First line\n> Second line\n\n- [x] Checked\n\n' +
          '| Name | Value |\n| --- | --- |\n| Item | 2 |\n\n<strong>Literal HTML</strong>\n\n' + '笔记😀'.repeat(120) +
          '\n\n' + mainEntries.join('\n\n');
        const mainHtml = '<h4>Example saved note</h4><blockquote><p><span>First line</span><br>\n<span>Second line</span></p></blockquote>' +
          '<ul><li class="task-list-item"><input type="checkbox" checked disabled> Checked</li></ul>' +
          '<p>| Name | Value |<br>\n| --- | --- |<br>\n| Item | 2 |</p><p>&lt;strong&gt;Literal HTML&lt;/strong&gt;</p>' +
          '<p>' + '笔记😀'.repeat(120) + '</p>' + mainEntries.map(entry => '<p>' + entry + '</p>').join('');
        const topicDescription = 'Named subdirectories <em>路径😀</em>';
        const runtimeId = 'runtime-window-rollover-and-restoration';
        const topicMarkdown = '## Output note text\n\n  - An indented item\n<strong>Literal topic HTML</strong>\n内容😀\n';
        const topicHtml = '<h4>Output note text</h4><ul><li>An indented item</li></ul><p>&lt;strong&gt;Literal topic HTML&lt;/strong&gt;\n内容😀</p>';
        const updatedTopicMarkdown = 'Updated output text\n<strong>Still literal</strong>';
        const topicResponse = (id, note) => ({note_id:id, description:note.description, body:note.body, summary_html:note.html,
          markdown:'---\ndescription: ' + JSON.stringify(note.description) + '\n---\n' + note.body,
          updated_at:fixture.noteUpdatedAt, note_available:true});
        const cleanupCandidates = [secondId, '00000000-0000-4000-8000-000000000005', '00000000-0000-4000-8000-000000000006'];
        const fixture = { firstId, secondId, inheritedId, ownTitle, olderTitle, rows, cleanupCandidates,
          noteUpdatedAt:new Date(Date.now() - 25 * 3600000).toISOString(),
          mainWrittenAt:new Date(Date.now() - 2 * 3600000).toISOString(),
          mainReadAt:new Date(Date.now() - 3600000).toISOString(),
          initializations:0, lists:[], previews:[], hooks:[], updates:[], inheritance:'available', extraChildren:0,
          topics:new Map([
            [firstId, new Map([
              [runtimeId, {description:'ComfyUI VRAM release', body:'Runtime note text'}],
              ['output', {description:topicDescription, body:topicMarkdown, html:topicHtml}]
            ])],
            [secondId, new Map([['output', {description:'Root output settings', body:'Root output note'}]])],
            [ownChild.thread_id, new Map([
              ['output', {description:'Child output settings', body:'Child output note'}],
              ['setup', {description:'Child setup', body:'Child setup note'}]
            ])],
            [inheritedId, new Map([['output', {description:'Current output settings', body:'Current output note'}]])]
          ]),
          inheritedTopics:new Map([['output', {description:'Historical output settings', body:'Historical output note'}]]),
          ownChildAvailability:true, noteStoreAvailable:true, storeMissing:true };
        const notesFor = args => args.thread_id === inheritedId && args.from_fork === secondId
          ? fixture.inheritedTopics : fixture.topics.get(args.thread_id);
        const send = fields => frame.contentWindow.postMessage({jsonrpc:'2.0', ...fields}, '*');
        function postBarrier() { send({id:'test-barrier', method:'ping'}); }
        addEventListener('message', ({source, data}) => {
          if (source !== frame.contentWindow || data?.jsonrpc !== '2.0' || !data.id) return;
          const {id, method, params} = data;
          const reply = result => send({id, result});
          const tool = structuredContent => reply({structuredContent});
          const toolError = (code, message) => reply({isError:true, structuredContent:{code,message}});
          if (id === 'test-barrier') {
            fixture.barrierReached = true;
          } else if (method === 'ui/initialize') {
            if (++fixture.initializations === 1) send({id, error:{code:-32603, message:'Temporary bridge failure'}});
            else reply({hostContext:{theme:'dark', styles:{variables:{
              '--color-background-primary':'#181818', '--color-background-secondary':'#383838'
            }}}});
          } else if (method === 'tools/call') {
            const args = params.arguments;
            switch (params.name) {
              case 'handoff_list': {
                fixture.lists.push(args);
                if (fixture.storeMissing) {
                  const items = args.query === freshId ? [freshThread] : [];
                  const selected = args.selected_thread_id === freshId;
                  tool({items, total:items.length, page:1, total_pages:1, selected_available:selected ? true : null,
                    selected_archived:selected ? false : null, spawn_index_available:true, note_store_available:false});
                  break;
                }
                if (!fixture.noteStoreAvailable) {
                  tool({items:[], total:0, page:1, total_pages:1, selected_available:null, note_store_available:false});
                  break;
                }
                const hideSelected = fixture.hiddenMainAvailability !== undefined;
                const candidates = args.query === emptyId ? [emptyThread] : args.query === freshId ? [freshThread] : rows;
                const items = candidates.filter(row => (!hideSelected || row.thread_id !== args.selected_thread_id) &&
                  (args.archive_status === 'all' || row.archived === (args.archive_status === 'archived')));
                const selected = [...rows, emptyThread, freshThread].find(row => row.thread_id === args.selected_thread_id);
                tool({items, total:items.length, page:1, total_pages:1,
                  selected_available:hideSelected ? fixture.hiddenMainAvailability : args.selected_thread_id ? Boolean(selected) : null,
                  selected_archived:hideSelected ? null : selected?.archived, note_store_available:true});
                break;
              }
              case 'handoff_children': {
                fixture.requestedChildPage = args.page;
                fixture.childQuery = args.query;
                if (args.thread_id === freshId) {
                  tool({items:[], total:0, page:1, total_pages:1, spawn_index_available:true, note_store_available:!fixture.storeMissing,
                    can_include_inherited:false, inheritance_status:'available'});
                  break;
                }
                if (!fixture.noteStoreAvailable) {
                  tool({items:[], total:0, page:1, total_pages:1, spawn_index_available:true,
                    can_include_inherited:true, inheritance_status:'available', note_store_available:false});
                  break;
                }
                const candidates = [ownChild, olderChild, ...Array.from({length:fixture.extraChildren}, (_, i) => ({
                  ...ownChild, thread_id:'00000000-0000-4000-8000-' + String(i + 100).padStart(12, '0'),
                  latest_at:'2026-11-22T08:29:00Z', title:'/root/archived_' + (i + 1), archived:true
                }))];
                if (args.include_inherited && fixture.inheritance === 'available') candidates.push(inheritedChild);
                const matches = candidates.filter(row => (fixture.ownChildAvailability !== false || row !== ownChild || fixture.topics.get(row.thread_id)?.size) &&
                  (!args.query || [row.title, row.thread_id].some(value => value.toLowerCase().includes(args.query.toLowerCase()))));
                const total_pages = Math.max(1, Math.ceil(matches.length / args.limit));
                const page = Math.min(args.page, total_pages);
                const items = matches.slice((page - 1) * args.limit, page * args.limit);
                tool({items, total:matches.length, page, total_pages, spawn_index_available:true, note_store_available:true,
                  can_include_inherited:fixture.inheritance !== 'unavailable', inheritance_status:fixture.inheritance});
                break;
              }
              case 'handoff_read':
                fixture.lastReadArgs = args;
                if (!fixture.noteStoreAvailable && args.note_id) {
                  toolError('note_not_found', 'Topic not found.');
                } else if (!fixture.noteStoreAvailable) {
                  tool({markdown:null, body:null, note_available:null});
                } else if (args.from_fork === secondId && args.thread_id === inheritedId && fixture.inheritance !== 'available') {
                  reply({isError:true, content:[{type:'text', text:'Could not verify the fork history.'}]});
                } else if (args.note_id) {
                  const note = notesFor(args)?.get(args.note_id);
                  if (!note) toolError('note_not_found', 'Topic not found.');
                  else if (fixture.delayTopic === args.note_id) {
                    delete fixture.delayTopic;
                    fixture.topicReply = () => tool(topicResponse(args.note_id, note));
                  } else tool(topicResponse(args.note_id, note));
                } else if (args.from_fork === secondId && args.thread_id === inheritedId) {
                  tool({markdown:'Example fork snapshot', body:'Example fork snapshot', updated_at:fixture.noteUpdatedAt, note_available:true});
                } else if (args.thread_id === ownChild.thread_id && fixture.ownChildAvailability !== true) {
                  tool({markdown:null, body:null,
                    note_available:fixture.ownChildAvailability, has_topics:Boolean(notesFor(args)?.size)});
                } else if (args.thread_id === secondId || args.thread_id === emptyId || args.thread_id === freshId) {
                  tool({markdown:null, body:null, note_available:false});
                } else {
                  const markdown = args.thread_id === firstId ? mainMarkdown : 'Example saved note';
                  const summary_html = args.thread_id === firstId ? mainHtml : '<p>Example saved note</p>';
                  tool({markdown, body:markdown, summary_html, updated_at:fixture.mainWrittenAt, last_read_at:fixture.mainReadAt,
                    note_available:true});
                }
                break;
              case 'handoff_topics': {
                fixture.lastTopicList = args;
                if (!fixture.noteStoreAvailable) {
                  tool({items:[]});
                  break;
                }
                if (args.from_fork === secondId && args.thread_id === inheritedId && fixture.inheritance !== 'available') {
                  reply({isError:true, content:[{type:'text', text:'Could not verify the fork history.'}]});
                  break;
                }
                const items = Array.from(notesFor(args) ?? [], ([id, note]) => ({id, description:note.description, updated_at:fixture.noteUpdatedAt}));
                if (fixture.delayTopics === args.thread_id) {
                  delete fixture.delayTopics;
                  fixture.topicListReply = () => tool({items});
                } else tool({items});
                break;
              }
              case 'handoff_hook':
                fixture.hooks.push({args, finish:result => tool({version:'1.2.3',auto_enabled:false,message:'Checked.',...result}), fail:toolError});
                break;
              case 'handoff_update':
                fixture.updates.push({args, finish:tool});
                break;
              case 'handoff_cleanup':
                if (args.thread_ids) fixture.deletion = {ids:args.thread_ids, finish:tool};
                else fixture.previews.push(tool);
                break;
            }
          }
        });

        // Drive the ordinary request deadline without advancing visibility or UI timers.
        const panelTimers = new Map();
        let panelTime = 0;
        function controlPanelTimers() {
          const panel = frame.contentWindow;
          const schedule = panel.setTimeout.bind(panel);
          const cancel = panel.clearTimeout.bind(panel);
          panel.setTimeout = (callback, delay, ...args) => {
            if (delay < 25000) return schedule(callback, delay, ...args);
            const token = schedule(() => {}, 2147483647);
            panelTimers.set(token, {deadline:panelTime + delay, run:() => callback(...args)});
            return token;
          };
          panel.clearTimeout = token => {
            panelTimers.delete(token);
            cancel(token);
          };
        }
        function advancePanelTimers(elapsed) {
          panelTime += elapsed;
          const due = [...panelTimers].filter(([, timer]) => timer.deadline <= panelTime)
            .sort(([, left], [, right]) => left.deadline - right.deadline);
          for (const [token, timer] of due) {
            if (!panelTimers.has(token)) continue;
            frame.contentWindow.clearTimeout(token);
            timer.run();
          }
        }
        frame.src = '/panel';
        document.body.append(frame);
        </script>
        """;
}
