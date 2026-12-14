import z from '@deepseek-ai/schemastery';

// Neutral defaults: the consuming product passes its own profile.
const NEUTRAL_PROFILE = {enabled: false, label: '', logo: '', monochrome: false, title: 'Heron', subtitle: '',
  heroMarkSize: 84, modelNameOnly: false, tokens: null, language: null};

// Native settings propagate accepted profile edits to all connected browsers.
export const Config = z.object({
  profile: z.object({
    enabled: z.boolean().default(true),
    label: z.string().default(''),
    logo: z.string().default(''),
    monochrome: z.boolean().default(false),
    title: z.string().default(''),
    subtitle: z.string().default(''),
    // Empty-state mark size with the title and subtitle beneath it; 0 keeps the native headline mark.
    heroMarkSize: z.number().default(0),
    // Composer model caption shows the model name without its provider.
    modelNameOnly: z.boolean().default(false),
    tokens: z.union([z.dict(z.object({light: z.string().required(), dark: z.string().required()})), z.const(null)]).default(null),
    language: z.union([z.object({
      id: z.string().required(), label: z.string().required(), fallback: z.string().required(),
      dictionaries: z.dict(z.dict(z.string())).default({}),
    }), z.const(null)]).default(null),
  }).default(NEUTRAL_PROFILE).volatile(),
  defaultTheme: z.string().default(''),
  defaultLocale: z.string().default(''),
  installed: z.boolean().default(false).volatile(),
  // The defaults last applied; changed defaults apply once more, still only where the user has no choice.
  appliedDefaults: z.string().default('').volatile(),
});
