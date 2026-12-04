import unittest

import control
import skills


class SkillsAndControlTests(unittest.TestCase):
    def test_system_prompt_contains_skills_and_actions_schema(self):
        prompt = skills.build_system_prompt()
        self.assertIn("actions", prompt)
        self.assertIn("continue", prompt)
        self.assertIn("100px", prompt)
        self.assertIn("Ekran ve Fotoğraf Anlama", prompt)

    def test_parse_keys_supports_combos_and_single_chars(self):
        self.assertEqual(control.parse_keys("ctrl+shift+esc"), [0x11, 0x10, 0x1B])
        self.assertEqual(control.parse_keys("ctrl+l"), [0x11, ord("L")])
        self.assertEqual(control.parse_keys("alt+f4"), [0x12, 0x73])
        with self.assertRaises(ValueError):
            control.parse_keys("unknown_key_xyz")

    def test_to_screen_scales_and_clamps(self):
        shot = {"scale": 1.2, "screen_w": 1920, "screen_h": 1080}
        self.assertEqual(control.to_screen(500, 300, shot), (600, 360))
        self.assertEqual(control.to_screen(-20, 5000, shot), (0, 1079))


if __name__ == "__main__":
    unittest.main()
