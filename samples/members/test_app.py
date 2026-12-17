"""The members app's ordinary tests: one per handler, plus one restore test that starts from a member who has signed in.

python3 -m unittest -v test_app
They all pass. The bug they miss takes three steps to reach (see README.md).
"""
import unittest

from app import Refused, Team


class TeamTests(unittest.TestCase):
    def setUp(self):
        self.team = Team()
        self.team.invite("jeff")

    def status(self):
        return self.team.members["jeff"]["status"]

    def test_invite_starts_invited(self):
        self.assertEqual("invited", self.status())

    def test_sign_in_activates(self):
        self.team.change("jeff", "sign-in")
        self.assertEqual("active", self.status())

    def test_suspend_and_reactivate(self):
        self.team.change("jeff", "sign-in")
        self.team.change("jeff", "suspend")
        self.assertEqual("suspended", self.status())
        self.team.change("jeff", "reactivate")
        self.assertEqual("active", self.status())

    def test_remove_and_restore(self):
        self.team.change("jeff", "sign-in")
        self.team.change("jeff", "remove")
        self.assertEqual("removed", self.status())
        self.team.change("jeff", "restore")
        self.assertEqual("active", self.status())

    def test_restore_a_suspended_member(self):
        self.team.change("jeff", "sign-in")
        self.team.change("jeff", "suspend")
        self.team.change("jeff", "remove")
        self.team.change("jeff", "restore")
        self.assertEqual("active", self.status())

    def test_restore_refused_unless_removed(self):
        with self.assertRaises(Refused):
            self.team.change("jeff", "restore")

    def test_invite_twice_refused(self):
        with self.assertRaises(Refused):
            self.team.invite("jeff")


if __name__ == "__main__":
    unittest.main()
