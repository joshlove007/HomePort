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

test('only a check for what is still loading is the same for everybody', () => {
  assert.deepEqual(lines(page(`
    @if (_settings is null) { <p>Loading</p> } else { <MudTextField Label="Everybody" /> }
    @if (_isAdmin) { <MudTextField Label="Only Admins" /> } else { <MudTextField Label="Not Admins" /> }
    @foreach (var row in Rows) { <MudTextField Label="Each" /> }`)), [
    '\tEach\tadmins', '\tEverybody', '\tNot Admins\tadmins', '\tOnly Admins\tadmins',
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
