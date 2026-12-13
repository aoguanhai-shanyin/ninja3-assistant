import unittest

import numpy as np

from tools.diagnostics.warm_snow_multi_probe import inspect, parse_damage


class WarmSnowMultiProbeTest(unittest.TestCase):
    def setUp(self):
        self.reference = np.random.default_rng(1).integers(0, 255, (720, 1280, 3), dtype=np.uint8)

    def test_parse_damage(self):
        for text, expected in [
            ('0', 0),
            ('3,999,999', 3_999_999),
            (' 389.25 万 ', 3_892_500),
            ('400万', 4_000_000),
            ('4,010,000', 4_010_000),
            ('', None),
            ('400/500万', None),
            ('4.0', None),
            ('4O0万', None),
        ]:
            with self.subTest(text=text):
                self.assertEqual(parse_damage(text), expected)

    def test_other_pages_do_not_run_ocr(self):
        def ocr(_):
            self.fail('OCR called outside the confirmed daily page')

        self.assertIsNone(inspect(np.zeros_like(self.reference), self.reference, ocr)['at_target'])

    def test_target_requires_confirmed_reading(self):
        for ocr_text, target in [
            ('今日对何罗神造成伤害 399.9万', False),
            ('今日对何罗神造成伤害 4000000', True),
            ('今 日 对 何 罗 神 造 成 伤 害 0', False),
            ('今日对何罗神造成伤害', None),
            ('400万', None),
        ]:
            with self.subTest(ocr_text=ocr_text):
                self.assertIs(inspect(self.reference, self.reference, lambda _: ocr_text)['at_target'], target)


if __name__ == '__main__':
    unittest.main()
