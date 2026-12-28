'use strict';

const fs = require('node:fs');
const path = require('node:path');
const readline = require('node:readline');

function asset(name) {
  return fs.readFileSync(path.join(__dirname, name));
}

async function loadEngine() {
  const source = asset('bergamot-translator.js').toString('utf8');
  const loadBergamot = new Function(`${source}\nreturn loadBergamot;`)();
  const wasm = await new Promise((resolve, reject) => {
    const module = loadBergamot({
      wasmBinary: asset('bergamot.wasm'),
      INITIAL_MEMORY: 41_943_040,
      print: (line) => console.error(line),
      printErr: (line) => console.error(line),
      onAbort: () => reject(new Error('Bergamot could not initialize')),
      onRuntimeInitialized: () => queueMicrotask(() => resolve(module)),
    });
  });

  const fileBuffers = {
    model: asset('model.enko.intgemm.alphas.bin'),
    shortlist: asset('lex.50.50.enko.s2t.bin'),
    srcvocab: asset('srcvocab.enko.spm'),
    trgvocab: asset('trgvocab.enko.spm'),
  };

  function allocate(content, alignment) {
    const memory = new wasm.AlignedMemory(content.length, alignment);
    memory.getByteArrayView().set(content);
    return memory;
  }

  const requestedBeam = Number.parseInt(process.argv[2] || '1', 10);
  const defaultBeam = requestedBeam === 2 ? 2 : 1;
  const models = {};
  function getModel(beam) {
    const b = beam === 2 ? 2 : 1;
    if (models[b]) return models[b];
    const model = allocate(fileBuffers.model, 256);
    const shortlist = allocate(fileBuffers.shortlist, 64);
    const sourceVocab = allocate(fileBuffers.srcvocab, 64);
    const targetVocab = allocate(fileBuffers.trgvocab, 64);
    const vocab = new wasm.AlignedMemoryList();
    vocab.push_back(sourceVocab);
    vocab.push_back(targetVocab);
    const config = {
      'beam-size': b,
      'normalize': 1.0,
      'word-penalty': 0,
      'max-length-break': 128,
      'mini-batch-words': 1024,
      'workspace': 128,
      'max-length-factor': 2.0,
      'skip-cost': b === 1,
      'cpu-threads': 0,
      'quiet': true,
      'quiet-translation': true,
      'gemm-precision': 'int8shiftAlphaAll',
      'alignment': 'soft',
    };
    const yaml = Object.entries(config).map(([key, value]) => `${key}: ${value}`).join('\n');
    models[b] = new wasm.TranslationModel('en', 'ko', yaml, model, shortlist, vocab, null);
    return models[b];
  }
  getModel(defaultBeam);
  const service = new wasm.BlockingService({ cacheSize: 0 });

  return function translate(texts, reqBeam) {
    const activeModel = getModel(reqBeam === 2 ? 2 : (reqBeam === 1 ? 1 : defaultBeam));
    const inputs = new wasm.VectorString();
    const options = new wasm.VectorResponseOptions();
    try {
      for (const text of texts) {
        inputs.push_back(text);
        options.push_back({ qualityScores: false, alignment: false, html: false });
      }
      const responses = service.translate(activeModel, inputs, options);
      try {
        const result = [];
        for (let i = 0; i < responses.size(); i++) {
          const response = responses.get(i);
          try { result.push(response.getTranslatedText()); }
          finally { response.delete(); }
        }
        return result;
      } finally { responses.delete(); }
    } finally {
      inputs.delete();
      options.delete();
    }
  };
}

function validateTexts(texts) {
  return Array.isArray(texts) && texts.length > 0 && texts.length <= 32 &&
    texts.every((text) => typeof text === 'string' && text.trim().length > 0 && text.length <= 2400);
}

async function main() {
  const translate = await loadEngine();
  process.stdout.write('{"ready":true}\n');

  const input = readline.createInterface({ input: process.stdin, crlfDelay: Infinity });
  for await (const line of input) {
    const trimmed = line.trim();
    if (!trimmed) continue;

    let payload;
    try {
      payload = JSON.parse(trimmed);
    } catch (error) {
      process.stdout.write(`${JSON.stringify({ id: 0, error: 'Invalid JSON' })}\n`);
      continue;
    }

    // Legacy array protocol support
    if (Array.isArray(payload)) {
      if (!validateTexts(payload)) {
        throw new Error('Invalid translation request');
      }
      process.stdout.write(`${JSON.stringify(translate(payload))}\n`);
      continue;
    }

    // Sequence-tagged protocol: { id, texts }
    const id = typeof payload.id === 'number' ? payload.id : 0;
    const texts = payload.texts;
    if (!validateTexts(texts)) {
      process.stdout.write(`${JSON.stringify({ id, error: 'Invalid translation request' })}\n`);
      continue;
    }

    try {
      const reqBeam = payload.beam_size === 2 ? 2 : (payload.beam_size === 1 ? 1 : undefined);
      const translations = translate(texts, reqBeam);
      process.stdout.write(`${JSON.stringify({ id, translations })}\n`);
    } catch (error) {
      const message = error && error.message ? error.message : 'Translation failed';
      process.stdout.write(`${JSON.stringify({ id, error: message })}\n`);
    }
  }
  process.exit(0);
}

main().catch((error) => {
  console.error(error && error.message ? error.message : String(error));
  process.exitCode = 1;
  process.stdin.destroy();
});
