import unittest
from types import SimpleNamespace
from unittest.mock import patch

from tools.replay.resolve_rope_contacts import ExposureReplay, classify
from tools.replay.rope_protection import Protection
from tools.replay.verify_rope_damage import _STAR


class ContactDecisionTests(unittest.TestCase):
    def setUp(self):
        self.rec = SimpleNamespace(times=[0., .04, .08, .12, .16], spans=[(0, 4)],
                                   frames=[[], [], [], [], []])
        self.scene = SimpleNamespace(recording=self.rec, raw=self.rec, segment=0, index=4,
                                     poses=[(i, 0., False) for i in range(5)], start_y=0., height=0.,
                                     upper=set(), bands=[[], [], [], [5]], _front_contact=lambda: False)

    def test_effect_must_not_erase_independent_incoming_objects(self):
        gold = Protection(effect="gold")
        self.assertEqual(classify(self.scene, gold), "skill_effect")
        self.rec.frames[3].append((_STAR, 40, 0, 80, 70))
        self.assertEqual(classify(self.scene, gold), "exposed")
        self.rec.frames[3].clear()
        self.scene._front_contact = lambda: True
        self.assertEqual(classify(self.scene, gold), "exposed")

    def test_unrelated_distant_object_cannot_veto_a_resumed_crossing(self):
        self.rec.frames[0] = [(_STAR, 155, 0, 80, 60)]
        self.rec.frames[1:4] = [[(_STAR, 115, 0, 80, 60), (_STAR, 600, 0, 80, 60)]] * 3
        self.rec.frames[4] = [(_STAR, 596, 0, 80, 60)]
        self.assertEqual(classify(self.scene, Protection()), "exposed")
        self.rec.frames[4].append((_STAR, 80, 0, 80, 60))
        self.assertEqual(classify(self.scene, Protection()), "still_ahead")

    def test_release_alone_cannot_remove_penalty_or_trigger_immunity(self):
        with patch("tools.replay.resolve_rope_contacts.ContactReplay._touching", return_value=True):
            replay = object.__new__(ExposureReplay)
            replay.__dict__.update(vars(self.scene))
            replay.states = [Protection(short_guard=True)] * 4
            self.assertTrue(replay._touching())
            replay.states[3] = Protection(shield=True)
            self.assertFalse(replay._touching())
            replay.states[3] = Protection(casting=True)
            self.assertFalse(replay._touching())
