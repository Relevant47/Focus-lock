const REPO = 'Relevant47/Focus-lock';

export default async function handler(req, res) {
  const os = (req.query.os || '').toLowerCase();
  const rawArch = (req.query.arch || '').toLowerCase();

  res.setHeader('Access-Control-Allow-Origin', '*');

  if (os !== 'win' && os !== 'mac') {
    return res.status(400).json({ ok: false, error: 'invalid_os' });
  }

  // Default arch is per-OS: x64 for Windows, arm64 for Mac (majority of new
  // Macs since 2020; the UA string does not expose mac arch so we can't infer).
  const arch = rawArch || (os === 'mac' ? 'arm64' : 'x64');

  // Authenticated GitHub API calls get 5,000 req/hr per token instead of the
  // 60 req/hr unauthenticated limit shared across the Vercel egress IP pool.
  // GITHUB_TOKEN is optional so local dev still works.
  const ghToken = process.env.GITHUB_TOKEN;
  let release;
  try {
    const resp = await fetch(`https://api.github.com/repos/${REPO}/releases/latest`, {
      headers: {
        Accept: 'application/vnd.github.v3+json',
        ...(ghToken ? { Authorization: `Bearer ${ghToken}` } : {}),
      },
    });
    if (resp.status === 404) return res.json({ ok: false, error: 'no_release' });
    if (!resp.ok) return res.json({ ok: false, error: 'api_error' });
    release = await resp.json();
  } catch {
    return res.json({ ok: false, error: 'api_error' });
  }

  const assets = release.assets || [];
  if (assets.length === 0) return res.json({ ok: false, error: 'no_release' });

  let asset;
  if (os === 'win') {
    if (arch === 'arm64') {
      asset = assets.find(a => /arm64|aarch64/i.test(a.name) && /\.(exe|msi)$/.test(a.name))
           || assets.find(a => /arm64|aarch64/i.test(a.name));
    } else if (arch === 'x86') {
      asset = assets.find(a => /[_-](x86|i686)[_-]/.test(a.name) && /\.(exe|msi)$/.test(a.name))
           || assets.find(a => /[_-](x86|i686)[_-]/.test(a.name));
    } else {
      asset = assets.find(a => /[_-]x64[_-]/.test(a.name) && a.name.endsWith('-setup.exe'))
           || assets.find(a => /[_-]x64[_-]/.test(a.name) && /\.(exe|msi)$/.test(a.name))
           || assets.find(a => a.name.endsWith('-setup.exe'))
           || assets.find(a => /\.(exe|msi)$/.test(a.name));
    }
  } else {
    // macOS User-Agent strings do not expose the CPU architecture (both Apple
    // Silicon and Intel browsers report "Intel Mac OS X"), so the landing page
    // asks the user and passes ?arch= explicitly.
    if (arch === 'x64' || arch === 'x86_64' || arch === 'intel') {
      asset = assets.find(a => /x64|x86_64/i.test(a.name) && a.name.endsWith('.dmg'))
           || assets.find(a => a.name.endsWith('.dmg'));
    } else {
      asset = assets.find(a => /aarch64|arm64/i.test(a.name) && a.name.endsWith('.dmg'))
           || assets.find(a => a.name.endsWith('.dmg'));
    }
  }

  if (!asset) return res.json({ ok: false, error: 'no_asset' });

  return res.json({ ok: true, url: asset.browser_download_url, version: release.tag_name });
}
