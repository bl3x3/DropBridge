"""Offline checks of the WinAWDL receiver after Apply-AwdlPatches.ps1."""
from concurrent.futures import ThreadPoolExecutor
from pathlib import Path
import sys
import tempfile
import threading
import unittest
from unittest import mock

sys.path.insert(0, str(Path(__file__).resolve().parents[2] / 'upstream' / 'winawdl' / 'airdrop'))
import cpio
import transfer


class ReceivedNames(unittest.TestCase):
    def setUp(self):
        tmp = tempfile.TemporaryDirectory()
        self.addCleanup(tmp.cleanup)
        self.dest = Path(tmp.name)

    def receive(self, *items):
        members = [(name, cpio.FILE_MODE, len(data), 0, [data]) for name, data in items]
        with tempfile.TemporaryFile() as raw:
            for chunk in transfer.encode_dvzip(cpio.write_archive(members)):
                raw.write(chunk)
            return transfer.store_upload(raw, str(self.dest), 'offline',
                                         transfer.ReceiveBudget(str(self.dest), 30))

    def test_files(self):
        original = '照片.夏天.jpg'
        (self.dest / original).write_bytes(b'keep')
        self.assertEqual(self.receive((original, b'one'), (original, b'two')),
                         ['照片.夏天-1.jpg', '照片.夏天-2.jpg'])
        self.assertEqual((self.dest / original).read_bytes(), b'keep')
        self.assertEqual((self.dest / '照片.夏天-1.jpg').read_bytes(), b'one')
        self.assertEqual((self.dest / '照片.夏天-2.jpg').read_bytes(), b'two')

    def test_gaps_and_extensionless(self):
        (self.dest / 'notes').write_bytes(b'a')
        (self.dest / 'notes-2').write_bytes(b'b')
        self.assertEqual(self.receive(('notes', b'c')), ['notes-1'])
        self.assertEqual((self.dest / 'notes-2').read_bytes(), b'b')

    def test_concurrent(self):
        def store(i):
            return self.receive(('a.txt', bytes([i])))[0]

        with ThreadPoolExecutor(2) as workers:
            names = list(workers.map(store, range(4)))
        self.assertEqual(set(names), {'a.txt', 'a-1.txt', 'a-2.txt', 'a-3.txt'})
        for i, name in enumerate(names):
            self.assertEqual((self.dest / name).read_bytes(), bytes([i]))

    def test_live_photo_with_dotted_stem(self):
        for number in ('', '-1', '-2'):
            saved = self.receive(('album.pvt/a.b.HEIC', b'pic'), ('album.pvt/a.b.MOV', b'movie'))
            self.assertEqual(saved, [f'a.b{number}.HEIC', f'a.b{number}.MOV'])

    def test_live_photo_reserves_partner_during_concurrent_upload(self):
        original = transfer.mark_as_downloaded
        for stem, first, second in [('pic', 'HEIC', 'MOV'), ('clip', 'MOV', 'HEIC')]:
            with self.subTest(first=first):
                ready = threading.Event()
                proceed = threading.Event()
                def pause(path):
                    original(path)
                    if Path(path).name == f'{stem}.{first}':
                        ready.set()
                        self.assertTrue(proceed.wait(5))
                with mock.patch.object(transfer, 'mark_as_downloaded', side_effect=pause), \
                        ThreadPoolExecutor(2) as pool:
                    live = pool.submit(self.receive, (f'p.pvt/{stem}.{first}', b'first'),
                                       (f'p.pvt/{stem}.{second}', b'partner'))
                    try:
                        self.assertTrue(ready.wait(3))
                        ordinary = pool.submit(self.receive, (f'{stem}.{second}', b'ordinary'))
                        self.assertEqual(ordinary.result(3), [f'{stem}-1.{second}'])
                    finally:
                        proceed.set()
                    self.assertEqual(live.result(3), [f'{stem}.{first}', f'{stem}.{second}'])
                self.assertEqual((self.dest / f'{stem}.{second}').read_bytes(), b'partner')
                self.assertEqual((self.dest / f'{stem}-1.{second}').read_bytes(), b'ordinary')
                self.assertFalse(transfer.LIVE_STEMS)

    def test_live_photo_rollback_releases_reservation(self):
        with mock.patch.object(transfer, 'mark_as_downloaded', side_effect=OSError('interrupted')):
            with self.assertRaises(OSError):
                self.receive(('p.pvt/x.HEIC', b'one'), ('p.pvt/x.MOV', b'two'))
        self.assertFalse(list(self.dest.iterdir()))
        self.assertFalse(transfer.LIVE_STEMS)
        self.assertEqual(self.receive(('x.MOV', b'later')), ['x.MOV'])

    def test_long_name(self):
        result = transfer.numbered('图' * 249 + '🌸.jpg', 1)
        self.assertTrue(result.endswith('-1.jpg'))
        self.assertLessEqual(len(result.encode('utf-16-le')) // 2, 255)


if __name__ == '__main__':
    unittest.main()
