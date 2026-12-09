"""Program locations for shared Windows media and earlier split/portable media."""


def console_directory(root):
    legacy = root / 'app'
    return legacy if legacy.is_dir() else root / 'desktop'


def program_directories(root):
    return [root / name for name in ('app', 'desktop') if (root / name).is_dir()]
