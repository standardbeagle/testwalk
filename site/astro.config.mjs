// @ts-check
import { defineConfig } from 'astro/config';
import starlight from '@astrojs/starlight';
import starlightLinksValidator from 'starlight-links-validator';

const SITE = 'https://dev.standardbeagle.com';
const BASE = '/testwalk';

export default defineConfig({
	site: SITE,
	base: BASE,
	integrations: [
		starlight({
			title: 'testwalk',
			description:
				'testwalk runs your app through every short sequence of actions its lifecycle model allows, and reports each sequence where the app ends in a different state from the one the model predicts.',
			logo: { src: './src/assets/icon.svg', alt: 'testwalk' },
			favicon: '/favicon.svg',
			head: [
				{ tag: 'meta', attrs: { property: 'og:image', content: `${SITE}${BASE}/og.png` } },
				{ tag: 'meta', attrs: { name: 'twitter:image', content: `${SITE}${BASE}/og.png` } },
				{ tag: 'meta', attrs: { property: 'og:image:width', content: '1200' } },
				{ tag: 'meta', attrs: { property: 'og:image:height', content: '630' } },
				{
					tag: 'script',
					attrs: { type: 'application/ld+json' },
					content: JSON.stringify({
						'@context': 'https://schema.org',
						'@type': 'SoftwareApplication',
						name: 'testwalk',
						applicationCategory: 'DeveloperApplication',
						operatingSystem: 'Linux',
						license: 'https://github.com/standardbeagle/testwalk#licence',
						codeRepository: 'https://github.com/standardbeagle/testwalk',
						url: `${SITE}${BASE}/`,
						description:
							'testwalk runs an app through every transition and pair of transitions its lifecycle model allows, plus refusal probes, and reports each step where the app ends in a different state from the one the model predicts.',
						offers: { '@type': 'Offer', price: '0', priceCurrency: 'USD' },
					}),
				},
			],
			social: [{ icon: 'github', label: 'GitHub', href: 'https://github.com/standardbeagle/testwalk' }],
			editLink: { baseUrl: 'https://github.com/standardbeagle/testwalk/edit/main/site/' },
			customCss: ['./src/styles/custom.css'],
			plugins: [starlightLinksValidator({ errorOnLocalLinks: false })],
			sidebar: [
				{
					label: 'Start here',
					items: [
						{ label: 'Quick start', slug: 'start/quick-start' },
						{ label: 'Install', slug: 'start/install' },
						{ label: 'Tutorial: find a state bug', slug: 'start/tutorial' },
						{ label: 'What to use where', slug: 'start/gaps' },
						{ label: 'Found in our own tools', slug: 'start/our-own-tools' },
					],
				},
				{
					label: 'Examples',
					items: [
						{ label: 'Overview', slug: 'examples' },
						{ label: 'A cancel and a completion race (.NET)', slug: 'examples/cancel-race' },
						{ label: 'A late ack in a job queue (Go)', slug: 'examples/jobqueue' },
						{ label: 'A slow answer shows the wrong customer (React)', slug: 'examples/customer-panel' },
						{ label: 'A pending save lands on the wrong note (React router)', slug: 'examples/notes-autosave' },
						{ label: 'A double charge on retry (TLA+)', slug: 'examples/checkout-retry' },
					],
				},
				{
					label: 'Concepts',
					items: [
						{ label: 'Tiers and verdicts', slug: 'concepts/tiers' },
						{ label: 'Drivers', slug: 'concepts/drivers' },
						{ label: 'Failure-first scheduling', slug: 'concepts/failure-first' },
						{ label: 'The models tier', slug: 'concepts/models' },
						{ label: 'Live notification', slug: 'concepts/notification' },
					],
				},
				{
					label: 'Driver guides',
					items: [
						{ label: '.NET', slug: 'drivers/dotnet' },
						{ label: 'Go', slug: 'drivers/go' },
						{ label: 'GoogleTest and CTest', slug: 'drivers/gtest-ctest' },
						{ label: 'Vitest and Playwright', slug: 'drivers/vitest-playwright' },
						{ label: 'Rust (cargo)', slug: 'drivers/rust' },
						{ label: 'Write your own driver', slug: 'drivers/custom' },
					],
				},
				{
					label: 'Models',
					items: [
						{ label: 'statewalk', slug: 'models/statewalk' },
						{ label: 'TLC on TLA+', slug: 'models/tlc' },
						{ label: 'Finding races with pause points', slug: 'models/races' },
						{ label: 'kw', slug: 'models/kw' },
					],
				},
				{
					label: 'Recipes',
					items: [
						{ label: 'CI', slug: 'recipes/ci' },
						{ label: 'FAQ', slug: 'recipes/faq' },
					],
				},
				{
					label: 'Reference',
					items: [
						{ label: 'Command line', slug: 'reference/cli' },
						{ label: 'testwalk.kdl', slug: 'reference/config' },
						{ label: 'Driver protocol', slug: 'reference/driver-protocol' },
						{ label: 'Scheduling', slug: 'reference/scheduling' },
					],
				},
			],
		}),
	],
});
