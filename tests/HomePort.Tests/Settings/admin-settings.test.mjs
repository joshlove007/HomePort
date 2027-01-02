// Node tests for admin-settings.mjs, which makes the list of settings Ctrl+K finds (run by AdminSettingsTests).
import { test } from 'node:test';
import assert from 'node:assert/strict';
import { linesOf } from './admin-settings.mjs';

const page = (body, head = '@page "/admin/test"\n@attribute [AdminNav("Test")]\n') => ['Admin/TestPage.razor', head + body];
const lines = (...files) => linesOf(files).map(line => line.replace('/admin/test\t', ''));

test('a card, its fields and the same label in two cards', () => {
  assert.deepEqual(lines(page(`
    <MudCard><MudText HtmlTag="h2">First &amp; best</MudText><MudTextField T="string" Label="Host" @bind-Value="_a" /></MudCard>
    <MudCard><h2>Second</h2><MudSwitch T="bool" Label="Host" /><label for="x">Port</label></MudCard>`)), [
    'First & best\t', 'First & best\tHost', 'Second\t', 'Second\tHost', 'Second\tPort',
  ]);
});

test('only a check for what is still loading is the same for everybody, and what an Admin does not see at first is left out', () => {
  assert.deepEqual(lines(page(`
    @if (_settings is null) { <p>Loading</p> } else { <MudTextField Label="Everybody" /> }
    @if (_isAdmin) { <MudTextField Label="Only Admins" /> } else { <MudTextField Label="Not Admins" /> }
    @foreach (var row in Rows) { <MudTextField Label="Each" /> }`)), [
    '\tEverybody', '\tOnly Admins\tadmins',
  ]);
});

test('words put together in code, second halves and dialogs are left out', () => {
  assert.deepEqual(lines(page(`
    <MudTextField Label="@($"Name of {App}")" /><MudTextField Label="@Title" />
    <MudSelect Label="Unit" aria-label="@($"{Label}: unit")" />
    <dialog><h2>Please wait</h2></dialog>
    <MudCheckBox T="bool"><span class="hp-choice-name">Never</span><span class="hp-choice-hint">For good.</span></MudCheckBox>
    @code { private string Title => "x < y"; }`)), ['\tNever']);
});

test('a component brings its own fields, with the words it was given, into the card around it', () => {
  const part = ['Admin/Part.razor', '<MudTextField Label="@Label" />@ChildContent\n@code { [Parameter] public string Label { get; set; } = "Usual"; [Parameter] public RenderFragment? ChildContent { get; set; } }'];
  assert.deepEqual(lines(page('<MudCard><h2>Card</h2><Part Label="Given"><label>Inside</label></Part><Part /></MudCard>'), part), [
    'Card\t', 'Card\tGiven', 'Card\tInside', 'Card\tUsual',
  ]);
});

test('a page that is not in the menu has no lines, and broken markup says where', () => {
  assert.deepEqual(lines(page('<label>Name</label>', '@page "/admin/test"\n')), []);
  assert.throws(() => lines(page('<div>\n<p></div>')), /TestPage\.razor:4: /);
});

test('what is in a closed editor says which button opens it, and is left out when nothing does', () => {
  const left = [];
  const found = linesOf([page(`
    <MudButton OnClick="Open">Add <b>app</b></MudButton><MudButton OnClick="Load">Refresh</MudButton>
    <MudSwitch T="bool" Label="Limit it" @bind-Value="_settings.Limited" />
    @if (_form is not null)
    {
        <MudTextField Label="Port" />
        @if (_form.Deep) { <MudTextField Label="Deeper" /> }
        <MudButton OnClick="() => _form = null">Cancel</MudButton>
    }
    @if (_settings.Limited) { <MudTextField Label="Limit" /> }
    @foreach (var row in _form2.Rows) { <MudTextField Label="Row" /> }
    <MudButton OnClick="() => _form2!.Rows.Add(new())">Add row</MudButton>
    @if (_report.Count > 0) { <MudTextField Label="Report" /> }
    @code { private void Open() => (_form, _error) = (new(), null); private async Task Load() { _report = []; _form = null; } }`)], undefined, left).map(line => line.split('\t').slice(2));
  assert.deepEqual(found, [
    ['Deeper', 'admins', 'press', 'Add app'], ['Limit', 'admins', 'turn on', 'Limit it'], ['Limit it'], ['Port', 'admins', 'press', 'Add app'], ['Row', 'admins', 'press', 'Add row'],
  ]);
  assert.deepEqual(left.map(({ key }) => key.split('\t')[2]), ['Report']);
});

test('what folds away says what unfolds it', () => {
  const found = linesOf([page(`
    <MudSwitch T="bool" Value="_ldap.Enabled" Label="Use a directory" /><MudCollapse Expanded="_ldap.Enabled"><MudTextField Label="Base DN" /></MudCollapse>
    @foreach (var i in Enumerable.Range(0, 4)) { <MudExpansionPanel Text="@($"Chart {i}: {Name(i)}")"><MudTextField Label="Size" /></MudExpansionPanel> }
    <MudExpansionPanel Text="More"><MudTextField Label="Less" /></MudExpansionPanel><MudExpansionPanel Expanded="true"><MudTextField Label="Open" /></MudExpansionPanel>
    <MudExpansionPanel Text="@Name(1)"><MudTextField Label="Unknown" /></MudExpansionPanel>`)]).map(line => line.split('\t').slice(2));
  assert.deepEqual(found, [['Base DN', '', 'turn on', 'Use a directory'], ['Less', '', 'unfold', 'More'], ['Open'], ['Use a directory']]);
});
