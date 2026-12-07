import test from 'node:test';
import assert from 'node:assert/strict';
import { readFileSync } from 'node:fs';

const source = readFileSync(new URL('../../src/features/task-test/quizRichContent.js', import.meta.url), 'utf8');
const { literalTextDocument, parseQuizDocument, quizRichValue, quizDocumentPlainText, normalizeQuizQuestions, setQuizQuestionEditorMode, hasQuizContent, quizHasInlineBlank } = await import(`data:text/javascript;base64,${Buffer.from(source).toString('base64')}`);

test('legacy TXT questions become literal Tiptap documents with blanks intact', () => {
  const old = 'Вставьте ___ в x < 7\nВторая строка `без Markdown`';
  const rich = quizRichValue('', old);
  const doc = parseQuizDocument(rich);
  assert.equal(doc.content[0].content[0].text, 'Вставьте ___ в x < 7');
  assert.equal(doc.content[1].content[0].text, 'Вторая строка `без Markdown`');
  assert.equal(quizDocumentPlainText(rich), old);
  assert.equal(quizHasInlineBlank({ promptContentJson: rich }), true);
});

test('learner normalizes TipTap from an API object or doubly serialized value before showing images', () => {
  const doc = { type: 'doc', content: [{ type: 'paragraph', content: [
    { type: 'text', text: 'Выберите рисунок:' },
    { type: 'image', attrs: { src: '/api/files/figure.png', width: 240 } },
  ] }] };
  const cases = [doc, JSON.stringify(doc), JSON.stringify(JSON.stringify(doc))];
  for (const incoming of cases) {
    const [question] = normalizeQuizQuestions([{
      id: 'q1', type: 'single-choice', prompt: 'Выберите рисунок: [Изображение]',
      promptContentJson: incoming,
      options: [{ key: 'a', text: '[Изображение]', contentJson: incoming }],
    }]);
    const renderedDoc = parseQuizDocument(question.promptContentJson);
    const choiceDoc = parseQuizDocument(question.options[0].contentJson);
    assert.equal(renderedDoc.content[0].content[1].attrs.src, '/api/files/figure.png');
    assert.equal(choiceDoc.content[0].content[1].attrs.src, '/api/files/figure.png');
    assert.notEqual(quizDocumentPlainText(question.promptContentJson), question.prompt);
    assert.equal(question.id, 'q1');
  }
});

test('one question mode controls all answers without altering their rich documents', () => {
  const rich = JSON.stringify({ type: 'doc', content: [{ type: 'paragraph', content: [
    { type: 'text', text: '7', marks: [{ type: 'superscript' }] },
  ] }] });
  const [q] = normalizeQuizQuestions([{ prompt: 'Сколько?', explanationContentJson: rich, options: [
    { key: 'a', text: '7' }, { key: 'b', text: '7', contentJson: rich, editorMode: 'rich' },
  ] }]);
  assert.equal(q.promptEditorMode, 'plain');
  assert.equal(q.options[0].editorMode, 'plain');
  assert.equal(q.options[1].editorMode, 'plain'); // Legacy per-option mode is ignored.
  assert.equal(q.options[1].contentJson, rich);
  assert.equal(q.optionsLayout, 'list');
  const enabled = setQuizQuestionEditorMode(q, 'rich');
  assert.equal(enabled.promptEditorMode, 'rich');
  assert.ok(enabled.options.every((option) => option.editorMode === 'rich'));
  assert.equal(enabled.options[1].contentJson, rich);
  assert.equal(enabled.explanationContentJson, rich);
  const disabled = setQuizQuestionEditorMode(enabled, 'plain');
  assert.equal(disabled.promptEditorMode, 'plain');
  assert.ok(disabled.options.every((option) => option.editorMode === 'plain'));
  assert.equal(disabled.options[1].contentJson, rich);
  assert.equal(disabled.explanationContentJson, rich);
  assert.equal(q.promptEditorMode, 'plain'); // No accidental mutation of the original.
  assert.equal(q.options[0].contentJson, quizRichValue('', '7'));

});

test('images and native MathML nodes count as question/choice content', () => {
  const rich = JSON.stringify({ type: 'doc', content: [{ type: 'paragraph', content: [
    { type: 'mathInline', attrs: { kind: 'fraction', numerator: '1', denominator: '7' } },
  ] }] });
  assert.equal(hasQuizContent(rich), true);
  assert.equal(quizDocumentPlainText(rich), '(1)/(7)');
  assert.equal(hasQuizContent(JSON.stringify({ type: 'doc', content: [{ type: 'image', attrs: { src: '/api/files/1' } }] })), true);
  assert.equal(hasQuizContent(JSON.stringify(literalTextDocument(''))), false);
});

test('LaTeX inline and display nodes remain visible and retain their source through editor modes', () => {
  const rich = JSON.stringify({ type: 'doc', content: [
    { type: 'paragraph', content: [
      { type: 'text', text: 'Решите: ' },
      { type: 'inlineMath', attrs: { latex: '\\frac{x^2+1}{7}' } },
    ] },
    { type: 'blockMath', attrs: { latex: '\\int_0^1 x^2\\,dx' } },
  ] });
  assert.equal(hasQuizContent(rich), true);
  assert.match(quizDocumentPlainText(rich), /frac\{x\^2\+1\}\{7\}/);
  assert.match(quizDocumentPlainText(rich), /int_0\^1/);
  const [q] = normalizeQuizQuestions([{ prompt: 'Условие', promptContentJson: rich, options: [
    { key: 'a', text: 'Ответ', contentJson: rich },
  ] }]);
  const toggle = setQuizQuestionEditorMode(q, 'rich');
  assert.equal(toggle.promptContentJson, rich);
  assert.equal(toggle.options[0].contentJson, rich);
  assert.equal(setQuizQuestionEditorMode(toggle, 'plain').options[0].contentJson, rich);
  assert.equal(quizRichValue(rich, 'Старый текст'), rich);
});

test('legacy Markdown normalization does not rewrite a Tiptap document containing LaTeX', async () => {
  const markdownSource = readFileSync(new URL('../../src/components/tiptap/markdownToTiptap.js', import.meta.url), 'utf8');
  const { normalizeLegacyTiptapDoc } = await import(`data:text/javascript;base64,${Buffer.from(markdownSource).toString('base64')}`);
  const doc = { type: 'doc', content: [
    { type: 'paragraph', content: [{ type: 'text', text: '### Заголовок' },
      { type: 'inlineMath', attrs: { latex: '\\frac{1}{2}' } }] },
    { type: 'blockMath', attrs: { latex: '\\sum_{i=1}^n i' } },
  ] };
  assert.equal(normalizeLegacyTiptapDoc(doc), doc);
});

test('math-only documents are not mistaken for empty TXT, and latex blanks cannot become fill inputs', () => {
  const latexDoc = JSON.stringify({ type: 'doc', content: [{ type: 'paragraph', content: [
    { type: 'inlineMath', attrs: { latex: 'x___y' } },
  ] }] });
  assert.equal(hasQuizContent(latexDoc), true);
  assert.equal(quizHasInlineBlank({ promptContentJson: latexDoc }), false);
  assert.equal(hasQuizContent(JSON.stringify({ type: 'doc', content: [{ type: 'blockMath', attrs: { latex: '\\sum_{i=1}^n i' } }] })), true);
  assert.equal(hasQuizContent(JSON.stringify({ type: 'doc', content: [{ type: 'blockMath', attrs: { latex: ' ' } }] })), false);
});

test('a fill blank split across marked text nodes remains answerable', () => {
  const rich = JSON.stringify({ type: 'doc', content: [{ type: 'paragraph', content: [
    { type: 'text', text: 'Вставьте __', marks: [{ type: 'bold' }] },
    { type: 'text', text: '_ здесь', marks: [{ type: 'italic' }] },
  ] }] });
  assert.equal(quizHasInlineBlank({ promptContentJson: rich }), true);
  const broken = JSON.stringify({ type: 'doc', content: [{ type: 'paragraph', content: [
    { type: 'text', text: '__' }, { type: 'image', attrs: { src: '/api/files/1' } }, { type: 'text', text: '_' },
  ] }] });
  assert.equal(quizHasInlineBlank({ promptContentJson: broken }), false);
});

test('an empty migrated document does not hide the original legacy text', () => {
  const richEmpty = JSON.stringify({ type: 'doc', content: [{ type: 'paragraph', content: [] }] });
  const recovered = quizRichValue(richEmpty, 'Старый вопрос');
  assert.equal(quizDocumentPlainText(recovered), 'Старый вопрос');
  assert.equal(hasQuizContent(richEmpty, 'Старый вопрос'), true);
  assert.equal(hasQuizContent(richEmpty, ''), false);
  const richContent = JSON.stringify({ type: 'doc', content: [{ type: 'paragraph', content: [
    { type: 'text', text: 'Новый вопрос', marks: [{ type: 'bold' }] },
  ] }] });
  assert.equal(quizRichValue(richContent, 'Старый вопрос'), richContent);
});
