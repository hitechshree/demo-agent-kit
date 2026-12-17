-- Reverts 0005: drops the deck tables and the persona meeting_slides option.
ALTER TABLE core.personas DROP COLUMN IF EXISTS meeting_slides;
DROP TABLE IF EXISTS knowledge.deck_slides;
DROP TABLE IF EXISTS knowledge.decks;
